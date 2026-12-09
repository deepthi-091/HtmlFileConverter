using System.Net;
using System.Net.Sockets;
using PuppeteerSharp;
using PuppeteerSharp.Media;

namespace HtmlFileConverter.Services;

/// HTML -> PDF via headless Chromium.
///
/// Uploaded HTML is untrusted, so every page is rendered with scripts off and with request
/// interception that blocks local files and anything resolving to a private address — a
/// document that says &lt;img src="http://169.254.169.254/..."&gt; must not turn this service into
/// an SSRF proxy for the network it runs in.
public sealed class HtmlPdfConverter(BrowserPool pool, ILogger<HtmlPdfConverter> logger)
{
    private static readonly int TimeoutSeconds =
        int.TryParse(Environment.GetEnvironmentVariable("RENDER_TIMEOUT_SECONDS"), out var s) && s > 0 ? s : 30;

    private static readonly int MaxConcurrentRenders =
        int.TryParse(Environment.GetEnvironmentVariable("MAX_CONCURRENT_RENDERS"), out var m) && m > 0 ? m : 4;

    /// Each render holds a Chromium page open, and a page full of images is not cheap. Without a
    /// cap, a burst of requests opens a page per request and the process dies of memory
    /// exhaustion. Callers queue here instead — nobody is refused, they just take turns.
    private static readonly SemaphoreSlim Renders = new(MaxConcurrentRenders, MaxConcurrentRenders);

    public async Task<byte[]> ConvertAsync(string html, global::PdfOptions? options, bool allowScripts, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(html))
            throw new ArgumentException("The HTML is empty — upload a file or type some HTML.");

        var (format, landscape, margins, background) = Resolve(options);

        // Acquire the browser BEFORE the clock starts. On a cold start this downloads Chromium,
        // which takes longer than any sane render timeout — charging that to the first request
        // would make it the one request that always fails.
        var browser = await pool.GetAsync().WaitAsync(ct);

        // Queue for a render slot. Waiting on the caller's token rather than the render timeout
        // means time spent queueing is not charged against the render, and a user who closes the
        // tab while waiting gives their place up immediately instead of holding it.
        await Renders.WaitAsync(ct);
        try
        {
            // Rendering itself cannot outlive the timeout, however patiently the client waits.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            var token = cts.Token;

            // A local handler, so the guard can capture this render's token and give up on a
            // slow DNS server instead of outliving the timeout it is supposed to obey.
            void OnRequest(object? sender, RequestEventArgs e) => _ = GuardAsync(e.Request, token);

            await using var page = await browser.NewPageAsync();
            try
            {
                // Scripts off by default: the uploaded document is somebody else's code.
                await page.SetJavaScriptEnabledAsync(allowScripts);
                await page.SetRequestInterceptionAsync(true);
                page.Request += OnRequest;

                // Load (not Networkidle0): Puppeteer does not support the networkidle conditions
                // for SetContent, and `load` is the right signal anyway — it fires once images
                // and stylesheets the document references have come in.
                await page.SetContentAsync(html, new SetContentOptions
                {
                    WaitUntil = [WaitUntilNavigation.Load],
                    Timeout = TimeoutSeconds * 1000
                }).WaitAsync(token);

                return await page.PdfDataAsync(new PuppeteerSharp.PdfOptions
                {
                    Format = format,
                    Landscape = landscape,
                    PrintBackground = background,
                    MarginOptions = margins
                }).WaitAsync(token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The linked token fired, not the client's — that is our own timeout.
                throw new TimeoutException($"Rendering took longer than {TimeoutSeconds}s and was cancelled.");
            }
            finally
            {
                page.Request -= OnRequest;
            }
        }
        finally
        {
            // Outside the inner try, so a failure to even open the page still frees the slot.
            Renders.Release();
        }
    }

    // ---------- SSRF guard ----------

    /// Fire-and-forget is the shape Puppeteer's event gives us; every path ends in a Continue or
    /// an Abort, so the request is never left hanging.
    private async Task GuardAsync(IRequest request, CancellationToken ct)
    {
        try
        {
            var url = request.Url;

            // SetContentAsync navigates to about:blank / data: before injecting the markup.
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                await request.ContinueAsync();
                return;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                await request.AbortAsync();
                return;
            }

            // file:// would hand the caller the server's filesystem.
            if (uri.Scheme is not ("http" or "https"))
            {
                logger.LogWarning("Blocked {Scheme} request from uploaded HTML: {Url}", uri.Scheme, url);
                await request.AbortAsync();
                return;
            }

            if (await IsPrivateAsync(uri.Host, ct))
            {
                logger.LogWarning("Blocked request to private address from uploaded HTML: {Url}", url);
                await request.AbortAsync();
                return;
            }

            await request.ContinueAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Request interception failed; aborting the request");
            try { await request.AbortAsync(); } catch { /* the page may already be gone */ }
        }
    }

    /// True if the host is, or resolves to, an address we must not let uploaded HTML reach.
    internal static async Task<bool> IsPrivateAsync(string host, CancellationToken ct)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            // The token matters here: a DNS server that never answers would otherwise keep this
            // lookup — and the render waiting on it — alive past the render timeout.
            try { addresses = await Dns.GetHostAddressesAsync(host, ct); }
            catch (SocketException) { return true; }        // unresolvable: refuse rather than guess
            catch (OperationCanceledException) { return true; } // timed out: same answer
        }

        return addresses.Length == 0 || addresses.Any(IsPrivate);
    }

    internal static bool IsPrivate(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] switch
            {
                0 => true,                                   // 0.0.0.0/8
                10 => true,                                  // 10.0.0.0/8
                127 => true,                                 // 127.0.0.0/8
                100 when b[1] >= 64 && b[1] <= 127 => true,  // 100.64.0.0/10 (carrier-grade NAT)
                169 when b[1] == 254 => true,                // 169.254.0.0/16 (cloud metadata)
                172 when b[1] >= 16 && b[1] <= 31 => true,   // 172.16.0.0/12
                192 when b[1] == 168 => true,                // 192.168.0.0/16
                198 when b[1] is 18 or 19 => true,           // 198.18.0.0/15 (benchmarking)
                >= 224 => true,                              // multicast + reserved
                _ => false
            };
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IPv6Any.Equals(ip)) return true;
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return true;
            return (ip.GetAddressBytes()[0] & 0xFE) == 0xFC; // fc00::/7 unique-local
        }

        return true;
    }

    // ---------- options ----------

    /// Maps the request's strings onto Chromium's settings, by hand. Anything unknown is a 400
    /// that names the values we accept, rather than a silent fallback to A4.
    private static (PaperFormat Format, bool Landscape, MarginOptions Margins, bool Background) Resolve(global::PdfOptions? o)
    {
        var size = (o?.PageSize ?? "A4").Trim().ToLowerInvariant();
        var orientation = (o?.Orientation ?? "portrait").Trim().ToLowerInvariant();
        var preset = (o?.MarginPreset ?? "normal").Trim().ToLowerInvariant();

        var format = size switch
        {
            "a4" => PaperFormat.A4,
            "letter" => PaperFormat.Letter,
            "legal" => PaperFormat.Legal,
            _ => throw new ArgumentException($"pageSize '{o?.PageSize}' is not supported. Use A4, Letter or Legal.")
        };

        var landscape = orientation switch
        {
            "portrait" => false,
            "landscape" => true,
            _ => throw new ArgumentException($"orientation '{o?.Orientation}' is not supported. Use portrait or landscape.")
        };

        var margins = preset switch
        {
            "none" => new MarginOptions { Top = "0", Bottom = "0", Left = "0", Right = "0" },
            "narrow" => new MarginOptions { Top = "10mm", Bottom = "10mm", Left = "10mm", Right = "10mm" },
            "normal" => new MarginOptions { Top = "18mm", Bottom = "20mm", Left = "16mm", Right = "16mm" },
            _ => throw new ArgumentException($"marginPreset '{o?.MarginPreset}' is not supported. Use none, narrow or normal.")
        };

        return (format, landscape, margins, o?.PrintBackground ?? true);
    }
}
