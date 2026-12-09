using PuppeteerSharp;

namespace HtmlFileConverter.Services;

/// One shared headless Chromium for the whole app — launching a browser per request costs
/// seconds. Pages are cheap, so each request gets its own page and disposes it; the browser
/// itself lives until shutdown.
public sealed class BrowserPool(ILogger<BrowserPool> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IBrowser? _browser;

    /// True once Chromium has been launched — /healthz reports this without forcing a launch.
    public bool IsStarted => _browser is { IsConnected: true };

    public async Task<IBrowser> GetAsync()
    {
        if (_browser is { IsConnected: true }) return _browser;

        // Concurrent first requests must not each download and launch their own Chromium.
        await _lock.WaitAsync();
        try
        {
            if (_browser is { IsConnected: true }) return _browser;

            var exe = Environment.GetEnvironmentVariable("PUPPETEER_EXECUTABLE_PATH");
            if (string.IsNullOrEmpty(exe))
            {
                // Local dev: Puppeteer downloads a known-good Chromium into ~/.local-chromium on first use.
                logger.LogInformation("PUPPETEER_EXECUTABLE_PATH not set — downloading Chromium (first run only)");
                await new BrowserFetcher().DownloadAsync();
            }
            else
            {
                // Docker/server: use the Chromium already installed in the image.
                logger.LogInformation("Using system Chromium at {Path}", exe);
            }

            _browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                Headless = true,
                ExecutablePath = string.IsNullOrEmpty(exe) ? null : exe,
                // --no-sandbox because the container runs unprivileged and has no sandbox capabilities.
                Args = ["--no-sandbox", "--disable-dev-shm-usage"]
            });
            logger.LogInformation("Chromium launched");
            return _browser;
        }
        finally { _lock.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
        _lock.Dispose();
    }
}
