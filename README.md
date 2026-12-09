# HtmlFileConverter

Converts uploaded HTML to PDF with headless Chromium, and optionally sends that PDF to a
printer attached to the server. Ships with a small web UI at `/`.

Two ways to print:

| | Who prints | How |
|---|---|---|
| **Print** (UI button) | the user's own printer | the PDF is loaded in a hidden frame and the browser's print dialog opens |
| **Send to printer** (UI button, `POST /api/v1/print`) | a printer attached to the server | the PDF is piped to CUPS via `lp` |

The second one is off by default and only appears in the UI when the server says it is on.

## Running it locally

```bash
cd HtmlFileConverter
dotnet run
```

Then open <http://localhost:5080>.

The first conversion is slow: with `PUPPETEER_EXECUTABLE_PATH` unset, PuppeteerSharp
downloads a matching Chromium (~150 MB) into `~/.local-chromium` before it can render.
Every run after that reuses it. Set the variable to a system Chromium to skip the download.

Requires the .NET 10 SDK. The only NuGet package is PuppeteerSharp.

## Environment variables

| Variable | Default | What it does |
|---|---|---|
| `PUPPETEER_EXECUTABLE_PATH` | *(unset)* | Path to an existing Chromium. Unset → Puppeteer downloads one on first use. |
| `RENDER_TIMEOUT_SECONDS` | `30` | Hard limit on one render. Exceeded → `504`. |
| `MAX_CONCURRENT_RENDERS` | `4` | How many PDFs render at once. Further requests queue rather than being refused. Raise it on a bigger server. |
| `ENABLE_PRINTING` | `false` | Turns on `/api/v1/print` and `/api/v1/printers`. Off → `503`. |
| `DEFAULT_PRINTER` | *(unset)* | CUPS queue used when the request names none. Unset → the system default queue. |

## Endpoints

### `POST /api/v1/convert` — upload a file

```bash
curl -X POST http://localhost:5080/api/v1/convert \
  -F "file=@sample.html" \
  -F "fileName=invoice" \
  -F "pageSize=A4" -F "orientation=portrait" -F "marginPreset=normal" \
  -o invoice.pdf
```

### `POST /api/v1/convert/raw` — send HTML as JSON

```bash
curl -X POST http://localhost:5080/api/v1/convert/raw \
  -H "Content-Type: application/json" \
  -d '{"html":"<h1>Hello</h1>","fileName":"hello","pageSize":"A4"}' \
  -o hello.pdf
```

### `POST /api/v1/print` — convert, then print on the server

```bash
curl -X POST http://localhost:5080/api/v1/print \
  -H "Content-Type: application/json" \
  -d '{"html":"<h1>Hello</h1>","fileName":"hello","copies":1}'
# 202 {"jobId":"Office-HP-214","printer":"Office-HP","status":"queued"}
```

### `GET /api/v1/printers` — CUPS queues

```bash
curl http://localhost:5080/api/v1/printers
# {"printers":["Office-HP","Reception-Brother"]}
```

### `GET /api/v1/config` — what the UI reads on load

```bash
curl http://localhost:5080/api/v1/config
# {"printingEnabled":false,"maxUploadBytes":26214400,"pageSizes":["A4","Letter","Legal"]}
```

### `GET /healthz`

```bash
curl http://localhost:5080/healthz
# {"status":"ok","chromium":"started"}
```

## PDF options

Accepted on every converting endpoint; anything else is a `400` naming the valid values.

| Field | Values | Default |
|---|---|---|
| `pageSize` | `A4`, `Letter`, `Legal` | `A4` |
| `orientation` | `portrait`, `landscape` | `portrait` |
| `marginPreset` | `none`, `narrow`, `normal` | `normal` |
| `printBackground` | `true`, `false` | `true` |
| `allowScripts` | `true`, `false` | `false` |

## Uploaded HTML is untrusted

The documents this service renders come from whoever calls it, so each page is rendered with:

- **JavaScript off.** Only `allowScripts: true` turns it on, per request.
- **No local file access.** `file://` requests from the document are aborted.
- **No reaching into the private network.** Every subresource host is resolved and blocked if
  it lands in `10/8`, `172.16/12`, `192.168/16`, `127/8`, `169.254/16` (cloud metadata),
  IPv6 loopback or unique-local. Unresolvable hosts are blocked too.
- **A render timeout** (`RENDER_TIMEOUT_SECONDS`), so one slow document cannot pin a page open.
- **A 25 MB request cap**, on both the body and the multipart length.

Printing shells out with `ProcessStartInfo.ArgumentList`, never a concatenated string, so a
printer name or document title in a request cannot become part of the command.

## Errors

Every failure comes back as `{ "error": "..." }`, with no stack trace.

| Status | When |
|---|---|
| `400` | Unknown option value, wrong file extension, empty HTML |
| `422` | Rendering or `lp` failed |
| `503` | Printing is disabled |
| `504` | Render exceeded the timeout |
| `500` | Anything else |

## Layout

```
Program.cs                  endpoints, error middleware, request records
Services/BrowserPool.cs     one shared Chromium for the process
Services/HtmlPdfConverter.cs  render + SSRF guard + option mapping
Services/PrintService.cs    lp / lpstat
wwwroot/                    index.html, app.css, app.js — the UI
sample.html                 test document
HtmlFileConverter.http      one request per endpoint
```
