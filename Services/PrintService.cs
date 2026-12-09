using System.Diagnostics;
using System.Text.RegularExpressions;

namespace HtmlFileConverter.Services;

/// Thrown when a print endpoint is called while ENABLE_PRINTING is off. The error middleware
/// turns this into a 503 — the feature exists, it just is not switched on here.
public sealed class PrintingDisabledException(string message) : Exception(message);

/// Sends a PDF to a CUPS queue by shelling out to `lp`, and lists queues with `lpstat`.
///
/// There is no maintained .NET client for IPP, and CUPS is already the thing that knows about
/// the printers on this host, so the command-line tools are the honest integration point. The
/// PDF goes to `lp` on stdin so no temp file is ever written.
public sealed partial class PrintService(ILogger<PrintService> logger)
{
    public static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("ENABLE_PRINTING"), "true", StringComparison.OrdinalIgnoreCase);

    private static string? DefaultPrinter => Environment.GetEnvironmentVariable("DEFAULT_PRINTER");

    [GeneratedRegex(@"request id is (\S+)")]
    private static partial Regex JobIdPattern();

    private static void EnsureEnabled()
    {
        if (!Enabled)
            throw new PrintingDisabledException("Server-side printing is disabled. Set ENABLE_PRINTING=true to turn it on.");
    }

    /// Queues the PDF and returns the CUPS job id, e.g. "Office-HP-214".
    public async Task<(string JobId, string Printer)> PrintAsync(byte[] pdf, string? printer, string? title, int copies, CancellationToken ct = default)
    {
        EnsureEnabled();

        if (copies is < 1 or > 50)
            throw new ArgumentException("copies must be between 1 and 50.");

        var target = string.IsNullOrWhiteSpace(printer) ? DefaultPrinter : printer;

        // ArgumentList, never a concatenated command string: a printer name or document title
        // from the request must not be able to become part of the command.
        var psi = new ProcessStartInfo("lp") { RedirectStandardInput = true };
        if (!string.IsNullOrWhiteSpace(target)) { psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(target); }
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add(copies.ToString());
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add(string.IsNullOrWhiteSpace(title) ? "document" : title);
        psi.ArgumentList.Add("-"); // read the document from stdin

        var (exit, stdout, stderr) = await RunAsync(psi, pdf, ct);
        if (exit != 0)
            throw new InvalidOperationException($"lp failed: {(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}");

        var jobId = JobIdPattern().Match(stdout) is { Success: true } m ? m.Groups[1].Value : "unknown";
        logger.LogInformation("Queued print job {JobId} on {Printer}", jobId, target ?? "(default)");
        return (jobId, target ?? "(default)");
    }

    /// Queue names from `lpstat -a`. Each line looks like "Office-HP accepting requests since ...".
    public async Task<string[]> ListPrintersAsync(CancellationToken ct = default)
    {
        EnsureEnabled();

        var psi = new ProcessStartInfo("lpstat");
        psi.ArgumentList.Add("-a");

        var (exit, stdout, stderr) = await RunAsync(psi, null, ct);

        // `lpstat -a` exits non-zero when no queues are configured; that is an empty list, not a failure.
        if (exit != 0 && !string.IsNullOrWhiteSpace(stderr) && !stderr.Contains("no destinations", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"lpstat failed: {stderr.Trim()}");

        return stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2)[0])
            .Where(name => name.Length > 0)
            .ToArray();
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(ProcessStartInfo psi, byte[]? stdin, CancellationToken ct)
    {
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            // Most often: CUPS client tools are not installed in this image.
            throw new InvalidOperationException($"Could not run '{psi.FileName}'. Is the CUPS client installed? ({ex.Message})");
        }

        // Start draining both output pipes BEFORE writing the document. The pipes are a fixed
        // size: if `lp` writes enough to fill one while we are still pushing a large PDF into
        // stdin, it blocks on its write, we block on ours, and neither side ever moves.
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);

        if (stdin is not null)
        {
            await process.StandardInput.BaseStream.WriteAsync(stdin, ct);
            process.StandardInput.Close();
        }

        await process.WaitForExitAsync(ct);

        return (process.ExitCode, await stdout, await stderr);
    }
}
