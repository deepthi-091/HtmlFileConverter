"use strict";

const $ = (id) => document.getElementById(id);

const SAMPLE = `<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8">
<title>Quarterly Summary</title>
<style>
  body { font: 14px/1.6 "Segoe UI", system-ui, sans-serif; color: #1f2933; margin: 32px; }
  h1 { color: #1a3d6d; border-bottom: 2px solid #1a3d6d; padding-bottom: 6px; }
  table { border-collapse: collapse; width: 100%; margin: 18px 0; }
  th, td { border: 1px solid #dde3ea; padding: 8px 10px; text-align: left; }
  th { background: #e8eef7; color: #1a3d6d; }
  tr:nth-child(even) td { background: #f7f9fc; }
  .note { background: #fffbe6; border-left: 4px solid #f0c000; padding: 10px 14px; }
</style>
</head>
<body>
  <h1>Quarterly Summary</h1>

  <p>Edit this HTML on the left and the preview updates as you type. When it looks
  right, use <strong>Download PDF</strong> to save it, or <strong>Print</strong> to send
  it straight to your printer.</p>

  <table>
    <thead>
      <tr><th>Region</th><th>Orders</th><th>Revenue</th></tr>
    </thead>
    <tbody>
      <tr><td>South</td><td>1,284</td><td>₹ 18,40,000</td></tr>
      <tr><td>West</td><td>967</td><td>₹ 14,05,500</td></tr>
      <tr><td>North</td><td>712</td><td>₹ 9,88,250</td></tr>
    </tbody>
  </table>

  <h2>Next steps</h2>
  <ul>
    <li>Confirm the September reconciliation</li>
    <li>Publish the revised price list</li>
    <li>Close the pending vendor invoices</li>
  </ul>

  <p class="note">Tip: page size, orientation and margins come from the toolbar above.</p>
</body>
</html>
`;

// ---------- shared helpers ----------

function debounce(fn, ms) {
  let t;
  return (...args) => { clearTimeout(t); t = setTimeout(() => fn(...args), ms); };
}

function showBusy(text) { $("busy-text").textContent = text; $("busy").hidden = false; }
function hideBusy() { $("busy").hidden = true; }

let toastTimer;
function toast(msg, isError = false) {
  const t = $("toast");
  t.textContent = msg;
  t.className = "toast" + (isError ? " error" : "");
  t.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => (t.hidden = true), isError ? 7000 : 2500);
}

async function errorMessage(res) {
  try {
    const body = await res.json();
    return body.error || body.title || `Request failed (${res.status})`;
  } catch {
    return `Request failed (${res.status})`;
  }
}

function saveBlob(blob, name) {
  const url = URL.createObjectURL(blob);
  const a = Object.assign(document.createElement("a"), { href: url, download: name });
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

function baseName(fileName) { return fileName.replace(/\.[^.]+$/, ""); }

// Wires drag-and-drop on `el` to call `onFile` with the first dropped file.
function enableDrop(el, onFile) {
  let depth = 0;
  el.addEventListener("dragenter", (e) => { e.preventDefault(); depth++; el.classList.add("dragging"); });
  el.addEventListener("dragleave", () => { if (--depth === 0) el.classList.remove("dragging"); });
  el.addEventListener("dragover", (e) => e.preventDefault());
  el.addEventListener("drop", (e) => {
    e.preventDefault();
    depth = 0;
    el.classList.remove("dragging");
    const file = e.dataTransfer.files[0];
    if (file) onFile(file);
  });
}

// ---------- editor + live preview ----------

const htmlInput = $("html-input");
htmlInput.value = SAMPLE;

// No server call: the browser already renders HTML. The iframe is sandboxed with no
// allow- flags, so scripts in the pasted document cannot run here.
function refreshPreview() { $("preview").srcdoc = htmlInput.value; }
refreshPreview();
htmlInput.addEventListener("input", debounce(refreshPreview, 300));

function name() { return $("out-name").value.trim() || "document"; }

function pdfOptions() {
  return {
    pageSize: $("page-size").value,
    orientation: $("orientation").value,
    marginPreset: $("margins").value,
    printBackground: $("print-bg").checked,
  };
}

// ---------- loading a file ----------

async function loadHtmlFile(file) {
  if (!/\.(html|htm)$/i.test(file.name)) {
    toast("Choose a .html or .htm file.", true);
    return;
  }
  htmlInput.value = await file.text();
  $("out-name").value = baseName(file.name);
  refreshPreview();
}

$("html-file").addEventListener("change", (e) => {
  if (e.target.files[0]) loadHtmlFile(e.target.files[0]);
  e.target.value = "";
});
enableDrop($("html-drop"), loadHtmlFile);

// ---------- conversion ----------

const actionButtons = [$("dl-pdf"), $("print-local"), $("print-server")];
function setBusyButtons(busy) { actionButtons.forEach((b) => (b.disabled = busy)); }

// One converter, shared by every button that needs a PDF.
async function convert() {
  const html = htmlInput.value;
  if (!html.trim()) { toast("Nothing to convert — the editor is empty.", true); return null; }
  const res = await fetch("api/v1/convert/raw", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ html, fileName: name(), ...pdfOptions() }),
  });
  if (!res.ok) throw new Error(await errorMessage(res));
  return res.blob();
}

$("dl-pdf").addEventListener("click", async () => {
  const fileName = name();
  showBusy("Creating PDF…");
  setBusyButtons(true);
  try {
    const blob = await convert();
    if (!blob) return;
    saveBlob(blob, `${fileName}.pdf`);
    toast(`${fileName}.pdf downloaded`);
  } catch (err) {
    toast(err.message, true);
  } finally {
    setBusyButtons(false);
    hideBusy();
  }
});

// Print on the user's own printer, through the browser/OS print dialog.
$("print-local").addEventListener("click", async () => {
  showBusy("Preparing to print…");
  setBusyButtons(true);
  try {
    const blob = await convert();
    if (!blob) return;

    const url = URL.createObjectURL(blob);
    const frame = $("print-frame");
    let done = false;

    // Some browsers refuse to print a blob PDF from a hidden frame. When that happens —
    // or when onload never fires — fall back to opening the PDF in a tab.
    const fallback = (why) => {
      if (done) return;
      done = true;
      window.open(url);
      toast("Opened in a new tab — use your browser's Print option.");
      if (why) console.warn("Inline print failed:", why);
      setTimeout(() => URL.revokeObjectURL(url), 60000);
    };

    const timer = setTimeout(() => fallback("the PDF did not load in time"), 5000);

    frame.onload = () => {
      clearTimeout(timer);
      if (done) return;
      try {
        frame.contentWindow.focus();
        frame.contentWindow.print();
        done = true;
        setTimeout(() => URL.revokeObjectURL(url), 60000);
      } catch (err) {
        fallback(err);
      }
    };
    frame.src = url;
  } catch (err) {
    toast(err.message, true);
  } finally {
    setBusyButtons(false);
    hideBusy();
  }
});

// ---------- server-side printing (CUPS) ----------

// Only offered when the server says printing is switched on.
fetch("api/v1/config")
  .then((r) => (r.ok ? r.json() : null))
  .then((cfg) => { if (cfg?.printingEnabled) $("print-server").hidden = false; })
  .catch(() => { /* leave the button hidden */ });

$("print-server").addEventListener("click", async () => {
  const html = htmlInput.value;
  if (!html.trim()) { toast("Nothing to print — the editor is empty.", true); return; }

  showBusy("Sending to the printer…");
  setBusyButtons(true);
  try {
    const res = await fetch("api/v1/print", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ html, fileName: name(), ...pdfOptions() }),
    });
    if (!res.ok) throw new Error(await errorMessage(res));
    const { jobId, printer } = await res.json();
    toast(`Sent to ${printer} — job ${jobId}`);
  } catch (err) {
    toast(err.message, true);
  } finally {
    setBusyButtons(false);
    hideBusy();
  }
});
