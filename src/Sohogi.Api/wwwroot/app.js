"use strict";

const $ = (id) => document.getElementById(id);
const form = $("ask-form");
const questionBox = $("question");
const providerSelect = $("provider");
const runBtn = $("run-btn");
const formError = $("form-error");
const log = $("log");
let currentMarkdown = "";
let source = null;

// ---------- providers ----------
async function loadProviders() {
  try {
    const res = await fetch("/api/providers");
    const data = await res.json();
    providerSelect.innerHTML = "";
    for (const p of data.providers) {
      const opt = document.createElement("option");
      opt.value = p.key;
      opt.textContent = `${p.displayName} — ${p.model}${p.configured ? "" : " (needs API key)"}`;
      opt.disabled = !p.configured;
      if (p.key === data.defaultProvider) opt.selected = true;
      providerSelect.appendChild(opt);
    }
    if (!data.providers.some((p) => p.configured)) {
      showError("No model is set up yet. Add a free Groq or Gemini API key on the server (see the README).");
      runBtn.disabled = true;
    }
  } catch {
    showError("Could not load the model list. Is the server running?");
  }
}

// ---------- form ----------
document.querySelectorAll("#examples .chip").forEach((chip) =>
  chip.addEventListener("click", () => { questionBox.value = chip.textContent; questionBox.focus(); }));

form.addEventListener("submit", async (e) => {
  e.preventDefault();
  hideError();
  const question = questionBox.value.trim();
  if (question.length < 5) return showError("Please ask a longer question.");

  resetUi();
  runBtn.disabled = true;
  runBtn.textContent = "Agents working…";

  try {
    const res = await fetch("/api/runs", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ question, provider: providerSelect.value }),
    });
    const data = await res.json();
    if (!res.ok) throw new Error(data.error || `Request failed (${res.status})`);
    listen(data.id);
  } catch (err) {
    showError(err.message);
    finish();
  }
});

// ---------- live events (Server-Sent Events) ----------
function listen(runId) {
  source?.close();
  source = new EventSource(`/api/runs/${runId}/events`);
  source.onmessage = (msg) => handleEvent(JSON.parse(msg.data));
  source.onerror = () => {
    // EventSource reconnects automatically; the server replays history, and the
    // client-side de-dup below ignores events already shown.
  };
}

const seen = new Set();
function handleEvent(ev) {
  const key = `${ev.timestamp}|${ev.type}|${ev.message}`;
  if (seen.has(key)) return;
  seen.add(key);

  const card = document.querySelector(`.agent[data-agent="${ev.agent}"]`);
  switch (ev.type) {
    case "AgentStarted":
      setAgent(card, "working", ev.message);
      break;
    case "AgentProgress":
      setAgent(card, "working", ev.message);
      break;
    case "AgentCompleted":
      setAgent(card, "done", ev.message);
      break;
    case "AgentFailed":
      setAgent(card, "failed", ev.message);
      break;
    case "ReportReady":
      renderReport(ev.data);
      break;
    case "RunCompleted":
      source?.close();
      finish();
      break;
    case "RunFailed":
      source?.close();
      document.querySelectorAll(".agent.working").forEach((c) => setAgent(c, "failed", "Stopped"));
      showError(ev.message);
      finish();
      break;
  }
  if (ev.type !== "ReportReady") addLog(ev);
}

function setAgent(card, state, text) {
  if (!card) return;
  card.classList.remove("working", "done", "failed");
  card.classList.add(state);
  card.querySelector(".state").textContent = text;
}

function addLog(ev) {
  if (log.querySelector(".muted")) log.innerHTML = "";
  const li = document.createElement("li");
  li.className = ev.agent.replace(/\s/g, "");
  if (ev.type === "RunFailed" || ev.type === "AgentFailed") li.classList.add("fail");
  const time = new Date(ev.timestamp).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
  li.innerHTML = `<span class="time">${time}</span><span class="who">${escapeHtml(ev.agent)}</span>${escapeHtml(ev.message)}`;
  log.appendChild(li);
  log.scrollTop = log.scrollHeight;
}

// ---------- report ----------
function renderReport(report) {
  currentMarkdown = report.markdown + "\n\n## Sources\n" +
    report.sources.map((s) => `${s.number}. [${s.title}](${s.url})`).join("\n");
  $("report").innerHTML = renderMarkdown(report.markdown);
  $("sources").innerHTML = report.sources.map((s) =>
    `<li id="src-${s.number}"><a href="${safeUrl(s.url)}" target="_blank" rel="noopener">${escapeHtml(s.title)}</a></li>`).join("");
  $("report-meta").textContent =
    `${report.approved ? "Approved" : "Best draft"} · score ${report.reviewScore}/10 · ${report.revisions} revision(s) · ${report.durationSeconds}s · ${report.model}`;
  $("report-card").hidden = false;
  $("report-card").scrollIntoView({ behavior: "smooth", block: "start" });
}

$("copy-btn").addEventListener("click", async () => {
  await navigator.clipboard.writeText(currentMarkdown);
  $("copy-btn").textContent = "Copied ✓";
  setTimeout(() => ($("copy-btn").textContent = "Copy Markdown"), 1500);
});

$("download-btn").addEventListener("click", () => {
  const blob = new Blob([currentMarkdown], { type: "text/markdown" });
  const a = document.createElement("a");
  a.href = URL.createObjectURL(blob);
  a.download = "sohogi-report.md";
  a.click();
  URL.revokeObjectURL(a.href);
});

/**
 * Small, safe Markdown renderer: everything is HTML-escaped first, then a limited
 * set of patterns (headings, lists, bold, italics, code, citations) is converted.
 * Model output is never inserted as raw HTML.
 */
function renderMarkdown(md) {
  const lines = escapeHtml(md).split(/\r?\n/);
  let html = "";
  let list = null;
  let para = [];

  const flushPara = () => { if (para.length) { html += `<p>${inline(para.join(" "))}</p>`; para = []; } };
  const closeList = () => { if (list) { html += `</${list}>`; list = null; } };

  for (const raw of lines) {
    const line = raw.trim();
    let m;
    if (!line) { flushPara(); closeList(); continue; }
    if ((m = line.match(/^(#{1,3})\s+(.*)$/))) {
      flushPara(); closeList();
      const level = m[1].length;
      html += `<h${level}>${inline(m[2])}</h${level}>`;
    } else if ((m = line.match(/^[-*]\s+(.*)$/))) {
      flushPara();
      if (list !== "ul") { closeList(); html += "<ul>"; list = "ul"; }
      html += `<li>${inline(m[1])}</li>`;
    } else if ((m = line.match(/^\d+[.)]\s+(.*)$/))) {
      flushPara();
      if (list !== "ol") { closeList(); html += "<ol>"; list = "ol"; }
      html += `<li>${inline(m[1])}</li>`;
    } else {
      closeList();
      para.push(line);
    }
  }
  flushPara(); closeList();
  return html;
}

function inline(text) {
  return text
    .replace(/`([^`]+)`/g, "<code>$1</code>")
    .replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>")
    .replace(/(^|[^*])\*([^*\s][^*]*)\*/g, "$1<em>$2</em>")
    .replace(/\[(\d{1,3})\]/g, '<a class="cite" href="#src-$1">[$1]</a>');
}

// ---------- helpers ----------
function escapeHtml(s) {
  return String(s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}
function safeUrl(url) {
  return /^https?:\/\//i.test(url) ? escapeHtml(url) : "#";
}
function showError(msg) { formError.textContent = msg; formError.hidden = false; }
function hideError() { formError.hidden = true; }
function finish() { runBtn.disabled = false; runBtn.textContent = "Run the agents"; }
function resetUi() {
  seen.clear();
  log.innerHTML = "";
  $("report-card").hidden = true;
  document.querySelectorAll(".agent").forEach((c) => {
    c.classList.remove("working", "done", "failed");
    c.querySelector(".state").textContent = "Idle";
  });
}

loadProviders();
