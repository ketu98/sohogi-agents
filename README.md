# Sohogi — Multi-Agent Research Workspace

Ask a question and watch a team of AI agents plan, research, analyse, write and review a **cited report**, live in your browser.

Built with **.NET 8, ASP.NET Core and plain HttpClient**. No vendor AI SDK, so the same code runs on a **local model (Ollama)** or a **hosted API (Groq, Gemini, OpenAI)** and you switch between them from a dropdown.

## How it works

```mermaid
flowchart LR
    Q([Question]) --> S[Super Agent<br/>plans tasks]
    S --> R1[Researcher 1]
    S --> R2[Researcher 2]
    S --> R3[Researcher n]
    R1 & R2 & R3 --> W{{Wikipedia}}
    R1 & R2 & R3 --> A[Analyst<br/>synthesises]
    A --> WR[Writer<br/>drafts report]
    WR --> RV[Reviewer<br/>scores 1-10]
    RV -- changes requested --> WR
    RV -- approved --> S2[Super Agent<br/>signs off] --> OUT([Cited report])
```

| Agent | Job |
|---|---|
| **Super Agent** | Splits the question into 2-4 focused research tasks, each with a search query, and signs off the final report. |
| **Researchers** | Run **in parallel** (bounded by a semaphore). Each searches Wikipedia, reads the articles and writes notes that cite sources as `[S1]`, `[S2]`. |
| **Analyst** | Synthesises all notes: key findings, agreements, conflicts and gaps. |
| **Writer** | Writes a structured Markdown report citing global source numbers `[1]`, `[2]`. |
| **Reviewer** | Scores the draft and sends it back with feedback until it is approved or the revision limit is hit. |

### Design decisions

- **Provider-agnostic LLM layer.** Ollama, Groq, Gemini, OpenAI and Azure OpenAI (v1) all expose an OpenAI-compatible `/chat/completions` endpoint, so a single `OpenAiCompatibleClient` behind an `ILlmClient` interface covers all of them. The agents never depend on a vendor SDK.
- **Resilience for free tiers.** Retries `429` and `5xx` with exponential backoff, honours `Retry-After`, and turns timeouts and auth errors into clear messages.
- **Robust to small local models.** JSON replies are extracted from prose or code fences. If planning fails, the Super Agent falls back to a single task instead of crashing, and `<think>` blocks from reasoning models are stripped.
- **Citations you can trust.** Each Researcher's local `[S1]` labels are remapped to global numbers, and duplicate sources are merged. The Reviewer also runs a **deterministic check**: a draft citing a source that doesn't exist is rejected even if the model approves it.
- **Live progress with Server-Sent Events.** Every agent step is an event. The server keeps each run's history, so a reconnecting browser replays it before streaming new events.
- **Safe rendering.** The UI escapes all model output before applying a small Markdown subset, so model output is never inserted as raw HTML.
- **Guard rails for a public demo.** Limits on concurrent runs, question length and run duration.

## Run it locally

**Prerequisites:** [.NET 8 SDK](https://dotnet.microsoft.com/download), plus either [Ollama](https://ollama.com) or a free API key.

### Option A: Ollama (free, private, offline)

```bash
ollama pull llama3.1:8b
dotnet run --project src/Sohogi.Api
# open http://localhost:5080
```

### Option B: Groq or Gemini (free tiers, faster)

```bash
# Groq:   https://console.groq.com/keys
# Gemini: https://aistudio.google.com/apikey
dotnet user-secrets --project src/Sohogi.Api init
dotnet user-secrets --project src/Sohogi.Api set "Llm:Providers:groq:ApiKey" "<your-key>"
dotnet run --project src/Sohogi.Api
```

Or use environment variables, e.g. `Llm__Providers__groq__ApiKey=<key>` and `Llm__DefaultProvider=groq`.

Providers that need a key show as **"(needs API key)"** in the dropdown until one is set. Change models in `src/Sohogi.Api/appsettings.json`.

## Run the tests

```bash
dotnet test
```

The tests use a scripted fake LLM and a fake search provider, so they run offline. They cover the full agent pipeline, the revision loop, the revision limit, the planning fallback, citation remapping and validation, JSON extraction, retry on 429, and Wikipedia response parsing.

## Deploy (Render free plan)

1. Push this repo to GitHub.
2. On Render, choose **New → Blueprint** and pick the repo. `render.yaml` builds the `Dockerfile`.
3. Add `Llm__Providers__groq__ApiKey` (and/or `gemini`) in the Render dashboard.

Free hosts can't run Ollama, so the public demo uses a hosted provider, while local runs can use Ollama.

## API

| Method | Path | Description |
|---|---|---|
| `GET` | `/api/providers` | Configured models and the default |
| `POST` | `/api/runs` | Start a run: `{ "question": "...", "provider": "groq" }` → `202 { id }` |
| `GET` | `/api/runs/{id}/events` | Live agent events (Server-Sent Events) |
| `GET` | `/api/runs/{id}` | Run status and final report |
| `GET` | `/api/health` | Health check |

## Project layout

```
src/Sohogi.Core     Agents, orchestration, LLM client, search (no web dependencies)
src/Sohogi.Api      ASP.NET Core minimal API, SSE streaming, run store, web UI (wwwroot)
tests/Sohogi.Tests  xUnit tests with fake LLM and search
```

## Roadmap

- More tools for Researchers (web search, PDFs, your own documents with RAG)
- Persist runs (PostgreSQL) and let users revisit past reports
- Token and cost tracking per agent

---

Built by **Aniket Ghosh** · MIT licence
