using HtmlFileConverter.Services;
using Microsoft.AspNetCore.Http.Features;

const long MaxUploadBytes = 25 * 1024 * 1024;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = MaxUploadBytes);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = MaxUploadBytes);
builder.Services.AddSingleton<BrowserPool>();
builder.Services.AddSingleton<HtmlPdfConverter>();
builder.Services.AddSingleton<PrintService>();

var app = builder.Build();

// Chromium is a child process, but it does not need shutting down by hand: BrowserPool is a
// singleton implementing IAsyncDisposable, so the DI container disposes it on shutdown and the
// browser goes with it.

// Turn failures into a readable JSON error instead of a bare 500. No stack traces go out.
app.Use(async (ctx, next) =>
{
    try { await next(ctx); }
    catch (Exception ex) when (!ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogError(ex, "Request failed: {Path}", ctx.Request.Path);

        // The messages we raise ourselves are written for the caller and are safe to return.
        // Anything else is a surprise, and its message can carry server paths or connection
        // strings — so it goes to the log, and the caller gets a flat sentence.
        (int Status, string Message) response = ex switch
        {
            PrintingDisabledException => (StatusCodes.Status503ServiceUnavailable, ex.Message),
            TimeoutException => (StatusCodes.Status504GatewayTimeout, ex.Message),
            ArgumentException => (StatusCodes.Status400BadRequest, ex.Message),
            InvalidOperationException => (StatusCodes.Status422UnprocessableEntity, ex.Message),
            _ => (StatusCodes.Status500InternalServerError, "Something went wrong. Check the server log for details.")
        };

        ctx.Response.StatusCode = response.Status;
        await ctx.Response.WriteAsJsonAsync(new { error = response.Message });
    }
});

app.UseDefaultFiles();   // serves wwwroot/index.html at "/"
// no-cache = the browser revalidates (cheap 304) on each load, so a redeploy never leaves stale app.js running.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = f => f.Context.Response.Headers.CacheControl = "no-cache"
});

// ---------- convert ----------

// Multipart upload: form field "file" = .html/.htm, plus the optional PDF option fields.
app.MapPost("/api/v1/convert", async (IFormFile file, HttpRequest http, HtmlPdfConverter converter, CancellationToken ct) =>
{
    var html = await ReadHtmlAsync(file, ct);
    var form = http.Form;
    var options = new PdfOptions(form["pageSize"], form["orientation"], form["marginPreset"], Flag(form["printBackground"]));
    var name = Safe(form["fileName"].FirstOrDefault() ?? Path.GetFileNameWithoutExtension(file.FileName));

    var pdf = await converter.ConvertAsync(html, options, Flag(form["allowScripts"]) ?? false, ct);
    return Results.File(pdf, "application/pdf", $"{name}.pdf");
}).DisableAntiforgery();

// JSON body: { html, fileName, pageSize, orientation, marginPreset, printBackground }
app.MapPost("/api/v1/convert/raw", async (ConvertRequest req, HtmlPdfConverter converter, CancellationToken ct) =>
{
    var pdf = await converter.ConvertAsync(req.Html, req.Options(), req.AllowScripts ?? false, ct);
    return Results.File(pdf, "application/pdf", $"{Safe(req.FileName)}.pdf");
});

// ---------- print ----------

// Converts, then hands the PDF to CUPS. 202: the job is queued, the paper comes out later.
app.MapPost("/api/v1/print", async (PrintRequest req, HtmlPdfConverter converter, PrintService printer, CancellationToken ct) =>
{
    var name = Safe(req.FileName);
    var pdf = await converter.ConvertAsync(req.Html, req.Options(), req.AllowScripts ?? false, ct);
    var (jobId, queue) = await printer.PrintAsync(pdf, req.Printer, name, req.Copies ?? 1, ct);
    return Results.Json(new { jobId, printer = queue, status = "queued" }, statusCode: StatusCodes.Status202Accepted);
});

app.MapGet("/api/v1/printers", async (PrintService printer, CancellationToken ct) =>
    Results.Ok(new { printers = await printer.ListPrintersAsync(ct) }));

// The UI calls this on load to decide whether to show the "Send to printer" button.
app.MapGet("/api/v1/config", () => Results.Ok(new
{
    printingEnabled = PrintService.Enabled,
    maxUploadBytes = MaxUploadBytes,
    pageSizes = new[] { "A4", "Letter", "Legal" }
}));

app.MapGet("/healthz", (BrowserPool p) => Results.Ok(new { status = "ok", chromium = p.IsStarted ? "started" : "not started" }));

app.Run();

// ---------- helpers ----------

/// Strips characters that cannot appear in a file name before it goes into Content-Disposition.
static string Safe(string? n) =>
    string.IsNullOrWhiteSpace(n) ? "document" : string.Concat(n.Split(Path.GetInvalidFileNameChars()));

/// Reads an uploaded .html/.htm file as text.
static async Task<string> ReadHtmlAsync(IFormFile file, CancellationToken ct)
{
    var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
    if (ext is not (".html" or ".htm"))
        throw new ArgumentException("Upload a .html or .htm file.");

    using var reader = new StreamReader(file.OpenReadStream());
    return await reader.ReadToEndAsync(ct);
}

/// Form fields arrive as strings; "true"/"on"/"1" all mean checked.
static bool? Flag(string? value) =>
    string.IsNullOrWhiteSpace(value) ? null : value is "true" or "on" or "1" or "True";

// ---------- requests ----------

public record PdfOptions(string? PageSize, string? Orientation, string? MarginPreset, bool? PrintBackground);

public record ConvertRequest(
    string Html, string? FileName,
    string? PageSize, string? Orientation, string? MarginPreset, bool? PrintBackground, bool? AllowScripts)
{
    public PdfOptions Options() => new(PageSize, Orientation, MarginPreset, PrintBackground);
}

public record PrintRequest(
    string Html, string? FileName, string? Printer, int? Copies,
    string? PageSize, string? Orientation, string? MarginPreset, bool? PrintBackground, bool? AllowScripts)
{
    public PdfOptions Options() => new(PageSize, Orientation, MarginPreset, PrintBackground);
}
