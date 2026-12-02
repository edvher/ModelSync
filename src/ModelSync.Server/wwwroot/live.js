// ModelSync frontend — the live-run page.
//
// What the CLI's `benchmark plan` / `benchmark run --provider live --live`
// does, from the browser: connection settings (API key, model, effort,
// endpoint), an experiment form, the offline plan, an explicit start with
// budgets, live progress, and the stored sessions to open, repeat or resume.
//
// The API key is sent to this server once and kept there in memory only; it
// is never stored in the browser and never comes back. The experiment form
// (no secret) is remembered in localStorage so a run is easy to repeat.

import { h, api, fmt, badge, pageHead, field, select, errorBanner, tile } from "./ui.js";

const FORM_KEY = "modelsync.live.form";
// Per API: its name, suggested model identifiers (free text — any identifier the account offers works), the
// default model when switching to it, and what the endpoint field means.
const APIS = {
  anthropic: { name: "Anthropic (Claude)", models: ["claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-2"], key: "sk-ant-…",
    modelLabel: "Model", endpoint: "default endpoint", endpointLabel: "Endpoint (optional)" },
  openai: { name: "OpenAI (GPT)", models: ["gpt-4o", "gpt-4o-mini", "gpt-4.1", "gpt-4.1-mini"], key: "sk-…",
    modelLabel: "Model", endpoint: "https://api.openai.com/v1", endpointLabel: "Endpoint (optional)" },
  "azure-openai": { name: "Azure OpenAI", models: [], key: "key of the Azure resource",
    modelLabel: "Deployment name", endpoint: "https://<resource>.openai.azure.com", endpointLabel: "Resource endpoint (required)" },
};
const CASES = {
  isolated: "six isolated families (synthetic)",
  controls: "ten controls (synthetic)",
  combined: "combined cases (synthetic)",
  library: "all 20 hand-written (synthetic)",
  history: "three history controls (synthetic)",
  "history-v2": "five corrected history cases (synthetic)",
  requirements: "seven cases with executable requirements (synthetic)",
  "optimization-pilot": "nine development cases of the optimization pilot (synthetic)",
  "original-isolated": "six isolated original cases",
  "original-combined": "four combined original cases",
  original: "all ten original cases",
};
const DEFAULTS = {
  provider: "live", experimentId: "", cases: "isolated", methods: null, repetitions: 1, radius: 1, seed: 42,
  maxCalls: 20, maxTokens: 150000, experimentMaxCalls: "", experimentMaxTokens: "", scopedTokenCap: "", skipSemanticOnError: false,
  analysisMaxOutputTokens: "", resolutionMaxOutputTokens: "", maxRetries: "",
  // Optimization study: everything at its default leaves a run exactly as it was before these settings existed.
  profileGate: "report-only", repair: "none", decisionProtocol: "v1", lexicon: "placeholder", packing: "first-fit-decreasing",
  maxTasksPerPack: "", retrievalRounds: "", retrievalTurns: "", retrievalInputCap: "", discoveryInAdaptive: false, refineEvidence: false,
};
// What the library uses when a model-call setting is left empty.
const CALL_DEFAULTS = { analysisMaxOutputTokens: 1024, resolutionMaxOutputTokens: 1024, maxRetries: 1 };

const put = (url, payload) => fetch(url, { method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify(payload) })
  .then(async (response) => {
    const body = await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(body.error || `${response.status} ${response.statusText}`);
    return body;
  });

const stamp = () => {
  const d = new Date();
  const p = (n) => String(n).padStart(2, "0");
  return `${d.getFullYear()}${p(d.getMonth() + 1)}${p(d.getDate())}-${p(d.getHours())}${p(d.getMinutes())}`;
};

/**
 * Reads a whole number as people type it: "8192", but also "8.192", "8,192" or "8 192" with a
 * thousands separator. Gives null for an empty field and NaN for anything else, so a typing
 * mistake is reported by name instead of being sent to the server.
 */
function wholeNumber(value) {
  if (value === "" || value === null || value === undefined) return null;
  if (typeof value === "number") return Number.isInteger(value) ? value : NaN;
  const text = String(value).trim();
  if (text === "") return null;
  if (/^\d+$/.test(text)) return Number(text);
  if (/^\d{1,3}([.,'\u00a0\u202f ]\d{3})+$/.test(text)) return Number(text.replace(/\D/g, ""));
  return NaN;
}
const number = wholeNumber;
const NUMERIC = {
  repetitions: "Repetitions", seed: "Seed", maxCalls: "Calls per run", maxTokens: "Tokens per run",
  experimentMaxCalls: "Calls, whole experiment", experimentMaxTokens: "Tokens, whole experiment", scopedTokenCap: "Scoped context cap",
  analysisMaxOutputTokens: "Analysis max output tokens", resolutionMaxOutputTokens: "Resolution max output tokens", maxRetries: "Max retries",
  maxTasksPerPack: "Tasks per request", retrievalRounds: "Retrieval rounds", retrievalTurns: "Analysis turns per task", retrievalInputCap: "Cumulative input per task",
};

export async function liveView(view) {
  const [options, initialConnection] = await Promise.all([api.get("/api/live/options"), api.get("/api/live/connection")]);
  let saved = {};
  try { saved = JSON.parse(localStorage.getItem(FORM_KEY) || "{}"); } catch { saved = {}; }

  const state = {
    connection: initialConnection,
    form: { ...DEFAULTS, ...saved, methods: saved.methods || [...options.methods] },
    plan: null, // { key, data } — a plan belongs to exactly the form it was computed for
    confirmed: false,
    notice: {}, // per card: { kind, text }
    test: null,
    current: null,
    sessions: [],
    opened: null, // session detail
  };
  for (const name of Object.keys(NUMERIC)) {
    const parsed = wholeNumber(state.form[name]);
    if (parsed !== null && !Number.isNaN(parsed)) state.form[name] = String(parsed);
  }
  if (!state.form.experimentId) state.form.experimentId = `${state.form.provider === "mock" ? "rehearsal" : "live"}-${stamp()}`;

  const root = h("div", {});
  const cards = { connection: h("div", {}), experiment: h("div", {}), run: h("div", {}), sessions: h("div", {}) };
  root.append(
    pageHead("Live runs",
      "Run an experiment against a real model from here instead of the command line: set the connection, plan what a run would send at most, give it a budget, start it, watch it, and repeat or resume it later. A plan and a rehearsal with the mock provider cost nothing; a live run and the connection test are billed by the provider."),
    cards.connection, cards.experiment, cards.run, cards.sessions);
  view.append(root);

  const request = () => ({
    provider: state.form.provider,
    experimentId: state.form.experimentId.trim(),
    cases: state.form.cases,
    methods: state.form.methods,
    repetitions: number(state.form.repetitions),
    radius: number(state.form.radius),
    seed: number(state.form.seed),
    maxCalls: number(state.form.maxCalls),
    maxTokens: number(state.form.maxTokens),
    experimentMaxCalls: number(state.form.experimentMaxCalls),
    experimentMaxTokens: number(state.form.experimentMaxTokens),
    scopedTokenCap: number(state.form.scopedTokenCap),
    skipSemanticOnError: state.form.skipSemanticOnError,
    analysisMaxOutputTokens: number(state.form.analysisMaxOutputTokens),
    resolutionMaxOutputTokens: number(state.form.resolutionMaxOutputTokens),
    maxRetries: number(state.form.maxRetries),
    profileGate: state.form.profileGate,
    repair: state.form.repair,
    decisionProtocol: state.form.decisionProtocol,
    lexicon: state.form.lexicon,
    packing: state.form.packing,
    maxTasksPerPack: number(state.form.maxTasksPerPack),
    retrievalRounds: number(state.form.retrievalRounds),
    retrievalTurns: number(state.form.retrievalTurns),
    retrievalInputCap: number(state.form.retrievalInputCap),
    discoveryInAdaptive: state.form.discoveryInAdaptive,
    refineEvidence: state.form.refineEvidence,
  });
  // The plan depends on everything except the name and the provider.
  const planKey = () => JSON.stringify({ ...request(), experimentId: null, provider: null });
  const remember = () => { try { localStorage.setItem(FORM_KEY, JSON.stringify(state.form)); } catch { /* private mode */ } };
  const running = () => state.current && state.current.state === "RUNNING";
  const banner = (card) => (state.notice[card] ? h("div", { class: `banner ${state.notice[card].kind}` }, state.notice[card].text) : null);

  // ---------------------------------------------------------------- connection

  function drawConnection() {
    const c = state.connection;
    const kind = APIS[c.api];
    const openaiLike = c.api !== "anthropic";
    const key = h("input", { type: "password", autocomplete: "off", placeholder: c.keySource === "entered" ? "a key is set — type to replace it" : kind.key, size: 34 });
    const model = h("input", { type: "text", value: c.model, list: "live-models", size: 22 });
    // OpenAI models without reasoning reject an effort, so "none" sends no such parameter there.
    const effort = select(openaiLike ? [["", "none (not sent)"], "low", "medium", "high"] : c.efforts, c.effort, () => {});
    const timeout = h("input", { type: "text", value: c.timeoutSeconds, size: 5, inputmode: "numeric" });
    const baseUrl = h("input", { type: "text", value: c.baseUrl || "", placeholder: kind.endpoint, size: 30 });
    const apiVersion = h("input", { type: "text", value: c.apiVersion || "", size: 12 });

    // Switching the API takes effect at once: the key entered for one service is never sent to another.
    const switchApi = async (api) => {
      if (api === c.api) return;
      try {
        state.connection = await put("/api/live/connection", { api, model: APIS[api].models[0] || "", effort: api === "anthropic" ? "medium" : "", baseUrl: "" });
        state.notice.connection = { kind: "", text: `Switched to ${APIS[api].name}. Enter the key for this service${api === "azure-openai" ? ", the resource endpoint and the deployment name" : ""} and save.` };
        state.test = null; state.confirmed = false;
      } catch (error) {
        state.notice.connection = { kind: "bad", text: error.message };
      }
      drawConnection(); drawExperiment();
    };

    const save = async () => {
      try {
        state.connection = await put("/api/live/connection", {
          api: c.api, apiKey: key.value || null, model: model.value, effort: effort.value, timeoutSeconds: wholeNumber(timeout.value) || 0, baseUrl: baseUrl.value,
          apiVersion: c.api === "azure-openai" ? apiVersion.value : null,
        });
        state.notice.connection = { kind: "good", text: "Connection saved. The key is held in the server's memory only and is gone when the server stops." };
        state.test = null;
      } catch (error) {
        state.notice.connection = { kind: "bad", text: error.message };
      }
      drawConnection(); drawExperiment();
    };
    const forget = async () => {
      state.connection = await api.del("/api/live/connection/key");
      state.notice.connection = { kind: "", text: "The entered key was removed from the server." };
      drawConnection(); drawExperiment();
    };
    const test = async () => {
      if (!confirm(`Send one small request to ${c.model} (${kind.name})?\n\nIt checks key, endpoint and model. It is a real request and is billed (a few tokens).`)) return;
      state.test = { pending: true };
      drawConnection();
      try {
        state.test = await api.post("/api/live/connection/test", { confirm: true });
      } catch (error) {
        state.test = { ok: false, error: "NOT_SENT", detail: error.message };
      }
      drawConnection();
    };

    const keyState = c.keySource === "entered" ? badge("key set here", "good")
      : c.keySource === "environment" ? badge(`key from ${c.keyVariable}`, "good") : badge("no key", "bad");
    const t = state.test;
    cards.connection.replaceChildren(h("div", { class: "card" },
      h("div", { class: "ed-cardhead" }, h("h2", {}, "1 · Connection"), h("div", { class: "row tight" }, keyState, badge(c.model || "no model", c.model ? "accent" : "bad"), c.effort ? badge(`effort ${c.effort}`) : null)),
      banner("connection"),
      h("div", { class: "row tight", style: "margin-bottom:12px" },
        h("span", { class: "live-label" }, "Service"),
        c.apis.map((api) => h("button", { class: api === c.api ? "ed-on" : "ghost", onclick: () => switchApi(api) }, APIS[api].name))),
      h("div", { class: "toolbar" },
        field("API key", key), field(kind.modelLabel, model), field("Reasoning effort", effort), field("Timeout (s)", timeout), field(kind.endpointLabel, baseUrl),
        c.api === "azure-openai" ? field("API version", apiVersion) : null,
        h("datalist", { id: "live-models" }, kind.models.map((m) => h("option", { value: m }))),
        h("button", { onclick: save }, "Save"),
        c.keySource === "entered" ? h("button", { class: "ghost", onclick: forget }, "Forget key") : null,
        h("button", { class: "secondary", disabled: c.keySource === "none" || (t && t.pending), onclick: test }, t && t.pending ? "Testing…" : "Test connection")),
      t && !t.pending ? h("div", { class: `banner ${t.ok ? "good" : "bad"}`, style: "margin:12px 0 0" },
        t.ok ? `Connected. The provider answered as ${t.returnedModel} in ${fmt.int(t.latencyMs)} ms (${fmt.int(t.inputTokens)} + ${fmt.int(t.outputTokens)} tokens).`
          : `No connection: ${t.error}${t.detail ? " — " + t.detail : ""}`) : null,
      h("p", { class: "muted small", style: "margin:10px 0 0" },
        "The key never leaves the server process and is not written to any file, log or result. These settings are accepted from this machine only. ",
        c.api === "openai" ? "The key must be an API key from platform.openai.com with API billing enabled; a ChatGPT subscription alone does not include API usage."
          : c.api === "azure-openai" ? "The model field is the name of your deployment in the Azure resource, not the model family." : "")));
  }

  // ---------------------------------------------------------------- experiment

  function drawExperiment() {
    const f = state.form;
    const set = (name, value) => {
      f[name] = value;
      // A name that was generated follows the provider, so a rehearsal is not filed as "live-…".
      if (name === "provider" && /^(live|rehearsal)-\d{8}-\d{4}$/.test(f.experimentId)) f.experimentId = `${value === "mock" ? "rehearsal" : "live"}-${stamp()}`;
      state.confirmed = false; remember(); drawExperiment();
    };
    /** The first numeric field that does not hold a whole number, as a message; null when all are fine. */
    const invalid = () => {
      for (const [name, title] of Object.entries(NUMERIC)) {
        if (Number.isNaN(wholeNumber(f[name]))) return `“${f[name]}” in “${title}” is not a whole number. Type it without decimals, for example 8192.`;
      }
      return null;
    };
    const text = (name, attrs = {}) => {
      const input = h("input", { type: "text", value: f[name] ?? "", ...attrs });
      input.addEventListener("change", () => {
        // A number typed with a thousands separator is shown the way it was understood.
        const parsed = name in NUMERIC ? wholeNumber(input.value) : null;
        set(name, name in NUMERIC && parsed !== null && !Number.isNaN(parsed) ? String(parsed) : input.value);
      });
      return input;
    };
    const live = f.provider === "live";
    const planned = state.plan && state.plan.key === planKey() ? state.plan.data : null;
    const caseOptions = options.cases.filter((c) => !c.startsWith("original") || state.connection.originalCasesAvailable).map((c) => [c, CASES[c] || c]);

    const plan = async () => {
      state.notice.experiment = null;
      if (invalid()) { state.plan = null; state.notice.experiment = { kind: "bad", text: invalid() }; drawExperiment(); return; }
      try {
        // A plan needs budgets to compare against; without an experiment budget it is computed against a placeholder and then proposed.
        const body = request();
        const proposing = !body.experimentMaxCalls || !body.experimentMaxTokens;
        if (proposing) { body.experimentMaxCalls = 1; body.experimentMaxTokens = 1; }
        const data = await api.post("/api/live/plan", body);
        if (proposing) {
          f.experimentMaxCalls = data.maxCalls; f.experimentMaxTokens = data.maxTokens; remember();
          state.notice.experiment = { kind: "", text: "No experiment budget was set, so the plan's upper bound was filled in. Lower it to spend less: runs the budget does not allow are recorded as not run." };
          state.plan = { key: planKey(), data: await api.post("/api/live/plan", request()) };
        } else {
          state.plan = { key: planKey(), data };
        }
      } catch (error) {
        state.plan = null;
        state.notice.experiment = { kind: "bad", text: error.message };
      }
      drawExperiment();
    };

    const start = async () => {
      if (invalid()) { state.notice.experiment = { kind: "bad", text: invalid() }; drawExperiment(); return; }
      try {
        state.current = await api.post("/api/live/runs", { ...request(), confirm: true });
        state.notice.experiment = null;
        state.confirmed = false;
        // The next run gets a new name: a session is never overwritten.
        f.experimentId = `${live ? "live" : "rehearsal"}-${stamp()}`;
        remember();
        follow();
      } catch (error) {
        state.notice.experiment = { kind: "bad", text: error.message };
      }
      drawExperiment(); drawRun();
    };

    const methods = h("div", { class: "row tight" }, options.methods.map((m) => h("label", { class: "check" },
      h("input", { type: "checkbox", checked: f.methods.includes(m), onchange: (event) => set("methods", event.target.checked ? [...f.methods, m] : f.methods.filter((x) => x !== m)) }), m)));

    const opt = options.optimization;
    const optimizationArms = h("div", { class: "row tight" }, options.optimizationMethods.map((m) => h("label", { class: "check" },
      h("input", { type: "checkbox", checked: f.methods.includes(m), onchange: (event) => set("methods", event.target.checked ? [...f.methods, m] : f.methods.filter((x) => x !== m)) }), m)));

    const keyMissing = live && state.connection.keySource === "none";
    const modelMissing = live && !state.connection.model;
    const canStart = planned && !running() && !keyMissing && !modelMissing && f.methods.length > 0 && (!live || state.confirmed);
    const why = running() ? "an experiment is running" : !planned ? "plan it first — the plan shows what it can send at most"
      : keyMissing ? "no API key in the connection" : modelMissing ? "no model in the connection" : live && !state.confirmed ? "tick the confirmation" : "";

    cards.experiment.replaceChildren(h("div", { class: "card" },
      h("div", { class: "ed-cardhead" }, h("h2", {}, "2 · Experiment"),
        h("div", { class: "row tight" },
          h("button", { class: live ? "ed-on" : "ghost", onclick: () => set("provider", "live") }, "Live model"),
          h("button", { class: !live ? "ed-on" : "ghost", onclick: () => set("provider", "mock") }, "Rehearsal (mock, free)"))),
      banner("experiment"),
      h("div", { class: "toolbar" },
        field("Name (the session directory)", text("experimentId", { size: 26 })),
        field("Cases", select(caseOptions, f.cases, (v) => set("cases", v))),
        field("Repetitions", text("repetitions", { size: 3, inputmode: "numeric" })),
        field("Radius", select(["0", "1", "2"], String(f.radius), (v) => set("radius", v))),
        field("Seed", text("seed", { size: 5, inputmode: "numeric" }))),
      !state.connection.originalCasesAvailable ? h("p", { class: "muted small" }, "The original MODELS 2025 cases are offered when the server is started with MODELSYNC_ORIGINAL_CASES pointing at a local checkout.") : null,
      h("div", { class: "live-block" }, h("div", { class: "live-label" }, "Arms"), methods,
        h("span", { class: "muted small" }, "The deterministic baseline (no model) always runs alongside.")),
      h("div", { class: "live-block" }, h("div", { class: "live-label" }, "Optimization arms"), optimizationArms,
        h("span", { class: "muted small" }, "Opt-in, none selected by default. The first four keep the V1 selector and change only the representation (compact bundles, compact context); the others use the hybrid selector. They speak protocol analysis/2 and are scored like every other arm.")),
      h("div", { class: "live-block" }, h("div", { class: "live-label" }, "Resolution"),
        h("div", { class: "toolbar" },
          field("Profile gate", select(opt.profileGates, f.profileGate, (v) => set("profileGate", v))),
          field("Repair", select(opt.repairs, f.repair, (v) => set("repair", v))),
          field("Decision protocol", select(opt.decisionProtocols, f.decisionProtocol, (v) => set("decisionProtocol", v))),
          field("Lexicon", select(opt.lexicons, f.lexicon, (v) => set("lexicon", v)))),
        h("span", { class: "muted small" }, "Defaults reproduce the first study: violations are reported, nothing is repaired, the first decision contract, the placeholder lexicon. “strict” publishes nothing whose merge introduces a violation of the declared profile (the run is then PROFILE_REJECTED — a profile verdict, not a failed mandatory choice); “dependency-aware” adds the repairs a decision makes necessary; “v2” gives the decider an effect summary per plan and asks for a reason code; “category-only” is the lexicon without examples.")),
      h("div", { class: "live-block" }, h("div", { class: "live-label" }, "Packing and retrieval"),
        h("div", { class: "toolbar" },
          field("Packing", select(opt.packings, f.packing, (v) => set("packing", v))),
          field("Tasks per request", text("maxTasksPerPack", { size: 4, inputmode: "numeric", placeholder: String(opt.defaults.maxTasksPerPack) })),
          field("Retrieval rounds", text("retrievalRounds", { size: 4, inputmode: "numeric", placeholder: String(opt.defaults.retrievalRounds) })),
          field("Analysis turns per task", text("retrievalTurns", { size: 4, inputmode: "numeric", placeholder: String(opt.defaults.retrievalTurns) })),
          field("Cumulative input per task", text("retrievalInputCap", { size: 8, inputmode: "numeric", placeholder: String(opt.defaults.retrievalInputCap) })),
          h("label", { class: "check" }, h("input", { type: "checkbox", checked: f.discoveryInAdaptive, onchange: (event) => set("discoveryInAdaptive", event.target.checked) }), "discovery in the adaptive arm"),
          h("label", { class: "check" }, h("input", { type: "checkbox", checked: f.refineEvidence, onchange: (event) => set("refineEvidence", event.target.checked) }), "refine broad evidence")),
        h("span", { class: "muted small" }, `These apply to the optimization arms only and do not change a legacy arm or its identity. Packing puts several tasks into one request (each is still validated on its own); retrieval is the bounded context loop of the adaptive arm. Versions: ${opt.versions.bundles} · ${opt.versions.analysisProtocol} · ${opt.versions.selector} (policy ${opt.versions.selectorPolicyHash}) · ${opt.versions.profile} · prompt ${opt.versions.analysisPromptV2} · schema ${opt.versions.analysisSchemaV2}.`)),
      h("div", { class: "live-block" }, h("div", { class: "live-label" }, "Model calls"),
        h("div", { class: "toolbar" },
          field("Analysis max output tokens", text("analysisMaxOutputTokens", { size: 8, inputmode: "numeric", placeholder: String(CALL_DEFAULTS.analysisMaxOutputTokens) })),
          field("Resolution max output tokens", text("resolutionMaxOutputTokens", { size: 8, inputmode: "numeric", placeholder: String(CALL_DEFAULTS.resolutionMaxOutputTokens) })),
          field("Max retries", text("maxRetries", { size: 4, inputmode: "numeric", placeholder: String(CALL_DEFAULTS.maxRetries) })),
          h("button", { class: "ghost", title: "8,192 / 4,096 output tokens, 1 retry", onclick: () => { f.analysisMaxOutputTokens = 8192; f.resolutionMaxOutputTokens = 4096; f.maxRetries = 1; state.confirmed = false; remember(); drawExperiment(); } }, "Use 8,192 / 4,096 / 1")),
        h("span", { class: "muted small" }, "The cap on one answer — detection (analysis) and decision (resolution). A reasoning model spends this cap on its reasoning as well, so a low cap ends as TRUNCATED: raise it. A retry repeats a call whose answer was unusable; it is a call against the budget. Higher caps raise the plan's token upper bound, so plan again and check the budgets.")),
      h("div", { class: "live-block" }, h("div", { class: "live-label" }, "Budget"),
        h("div", { class: "toolbar" },
          field("Calls per run", text("maxCalls", { size: 6, inputmode: "numeric" })),
          field("Tokens per run", text("maxTokens", { size: 9, inputmode: "numeric" })),
          field("Calls, whole experiment", text("experimentMaxCalls", { size: 7, inputmode: "numeric", placeholder: "from plan" })),
          field("Tokens, whole experiment", text("experimentMaxTokens", { size: 10, inputmode: "numeric", placeholder: "from plan" })),
          field("Scoped context cap (tokens)", text("scopedTokenCap", { size: 7, inputmode: "numeric", placeholder: "default" })),
          h("label", { class: "check" }, h("input", { type: "checkbox", checked: f.skipSemanticOnError, onchange: (e) => set("skipSemanticOnError", e.target.checked) }), "let native merges through when analysis fails")),
        h("span", { class: "muted small" }, "A call that would exceed a budget is not sent. Runs the experiment budget no longer allows are recorded as NOT_RUN_BUDGET — they stay in the results.")),
      h("div", { class: "row", style: "margin-top:12px" },
        h("button", { class: "secondary", onclick: plan }, planned ? "Plan again" : "Plan (calls nothing)"),
        live && planned ? h("label", { class: "check" }, h("input", { type: "checkbox", checked: state.confirmed, onchange: (e) => { state.confirmed = e.target.checked; drawExperiment(); } }),
          `I want to send up to ${fmt.int(Math.min(planned.maxCalls, f.experimentMaxCalls))} calls / ${fmt.int(Math.min(planned.maxTokens, f.experimentMaxTokens))} tokens to ${state.connection.model}; this is billed.`) : null,
        h("button", { disabled: !canStart, title: why, onclick: start }, live ? "Start live run" : "Start rehearsal"),
        why ? h("span", { class: "muted small" }, why) : null),
      planned ? planCard(planned) : null));
  }

  function planCard(p) {
    const fits = p.fitsExperimentBudget;
    return h("div", { class: "live-plan" },
      h("div", { class: "tiles" },
        tile("Runs", fmt.int(p.plannedRuns), `${p.cases} case(s) × ${p.methods.length} arm(s) + baseline × ${p.repetitions}`),
        tile("Calls", `${fmt.int(p.minCalls)} – ${fmt.int(p.maxCalls)}`, "at least – at most"),
        tile("Tokens, upper bound", fmt.int(p.maxTokens), `${fmt.int(p.detectionInputTokens)} estimated detection input`),
        tile("Experiment budget", `${fmt.int(p.experimentBudget.maxCalls)} calls`, `${fmt.int(p.experimentBudget.maxTotalTokens)} tokens`)),
      h("div", { class: `banner ${fits ? "good" : "warn"}` },
        fits ? "The upper bound fits the experiment budget: every run can complete."
          : "The upper bound does not fit the experiment budget. The run will stop spending when the budget is used; the remaining runs are recorded as not run.",
        p.runsExceedingPerRunBudget ? ` ${p.runsExceedingPerRunBudget} run(s) can exceed the per-run budget and would end as budget-exhausted.` : "",
        fits ? null : [" ", h("button", { class: "link", onclick: () => {
          state.form.experimentMaxCalls = p.maxCalls; state.form.experimentMaxTokens = p.maxTokens;
          state.plan = null; state.confirmed = false; remember(); drawExperiment();
        } }, `Set the experiment budget to the upper bound (${fmt.int(p.maxCalls)} calls / ${fmt.int(p.maxTokens)} tokens) and plan again`)]),
      h("div", { class: "table-wrap" }, h("table", { class: "compact" },
        h("thead", {}, h("tr", {}, h("th", {}, "Arm"), h("th", { class: "num" }, "Runs"), h("th", { class: "num" }, "Tasks"), h("th", { class: "num" }, "Over context cap"),
          h("th", { class: "num" }, "Min calls"), h("th", { class: "num" }, "Max calls"), h("th", { class: "num" }, "Detection input"), h("th", { class: "num" }, "Max tokens"))),
        h("tbody", {}, p.byMethod.map((m) => h("tr", {}, h("td", { class: "mono" }, m.method), h("td", { class: "num" }, fmt.int(m.runs)), h("td", { class: "num" }, fmt.int(m.readyTasks)),
          h("td", { class: "num" }, fmt.int(m.contextLimitTasks)), h("td", { class: "num" }, fmt.int(m.minCalls)), h("td", { class: "num" }, fmt.int(m.maxCalls)),
          h("td", { class: "num" }, fmt.int(m.detectionInputTokens)), h("td", { class: "num" }, fmt.int(m.maxTokens))))))),
      h("p", { class: "muted small" }, p.basis, " No provider was called for this plan."));
  }

  // ---------------------------------------------------------------- the run in progress

  // A budget meter turns amber and red as it fills; the progress meter does not — full is the goal there.
  const meter = (labelText, used, limit, budget = true) => {
    const share = limit > 0 ? Math.min(1, used / limit) : 0;
    return h("div", { class: "live-meter" },
      h("div", { class: "live-meter-head" }, h("span", {}, labelText), h("span", { class: "mono" }, `${fmt.int(used)} / ${fmt.int(limit)}`)),
      h("div", { class: "live-track" }, h("div", { class: `live-fill${!budget ? "" : share >= 1 ? " full" : share > 0.8 ? " high" : ""}`, style: `width:${(share * 100).toFixed(1)}%` })));
  };

  const executionBadge = (execution, text = execution) => badge(text, execution === "COMPLETE" ? "good" : execution === "NOT_RUN_BUDGET" || execution === "INTERRUPTED" ? "warn" : "bad");

  const runTable = (lines) => h("div", { class: "table-wrap live-scroll" }, h("table", { class: "compact" },
    h("thead", {}, h("tr", {}, h("th", {}, "Case"), h("th", {}, "Arm"), h("th", {}, "Run"), h("th", {}, "Merge"), h("th", { class: "num" }, "Calls"), h("th", { class: "num" }, "Tokens in"), h("th", { class: "num" }, "Tokens out"))),
    h("tbody", {}, lines.map((l) => h("tr", {}, h("td", { class: "mono" }, l.caseId), h("td", { class: "mono" }, l.method), h("td", {}, executionBadge(l.execution)),
      h("td", {}, l.status, l.errorCode ? h("span", { class: "muted small" }, ` · ${l.errorCode}`) : null),
      h("td", { class: "num" }, fmt.int(l.calls)), h("td", { class: "num" }, fmt.int(l.inputTokens)), h("td", { class: "num" }, fmt.int(l.outputTokens)))))));

  function drawRun() {
    const r = state.current;
    if (!r || r.state === "NONE") {
      cards.run.replaceChildren(h("div", { class: "card" }, h("h2", {}, "3 · Run"), h("div", { class: "empty" }, "Nothing is running. Plan an experiment above and start it.")));
      return;
    }
    const stateBadge = r.state === "RUNNING" ? badge("running", "accent") : r.state === "COMPLETED" ? badge("completed", "good") : r.state === "CANCELLED" ? badge("cancelled", "warn") : badge("failed", "bad");
    const done = r.resumedRuns + r.finishedRuns;
    const tokens = r.inputTokens + r.outputTokens;
    cards.run.replaceChildren(h("div", { class: "card" },
      h("div", { class: "ed-cardhead" },
        h("h2", {}, "3 · Run", h("span", { class: "count" }, r.experimentId)),
        h("div", { class: "row tight" }, stateBadge, badge(r.provider === "live" ? `live · ${r.model}` : "mock rehearsal", r.provider === "live" ? "accent" : ""),
          r.state === "RUNNING" ? h("button", { class: "ghost danger", onclick: cancel }, "Cancel") : null,
          r.state !== "RUNNING" ? h("button", { class: "ghost", onclick: () => open(r.session) }, "Open results") : null)),
      r.error ? h("div", { class: "banner bad" }, h("strong", {}, "The experiment could not be run. "), r.error) : null,
      r.state === "CANCELLED" ? h("div", { class: "banner warn" }, "Cancelled. What was recorded is kept; the session can be resumed from the list below.") : null,
      h("div", { class: "live-meters" },
        meter("Runs", done, r.plannedRuns, false),
        meter("Calls (experiment budget)", r.carriedCalls + r.calls, r.budget.calls),
        meter("Tokens (experiment budget)", r.carriedTokens + tokens, r.budget.tokens)),
      h("p", { class: "muted small" },
        r.activeRun ? `Now: ${r.activeRun}. ` : "",
        r.resumedRuns ? `${r.resumedRuns} run(s) were already recorded and are not repeated. ` : "",
        `This session: ${fmt.int(r.calls)} call(s), ${fmt.int(r.inputTokens)} input + ${fmt.int(r.outputTokens)} output tokens as reported by the provider. `,
        r.failedCalls ? `${r.failedCalls} call(s) failed — last: ${r.lastCallError}. ` : "",
        r.lastCallError && r.lastCallError.startsWith("TRUNCATED") ? "Truncated answers hit the output cap: raise “max output tokens” under Model calls and run again. " : "",
        `Per run at most ${fmt.int(r.budget.perRunCalls)} calls / ${fmt.int(r.budget.perRunTokens)} tokens. Results: ${r.directory}`),
      r.recent.length ? runTable(r.recent) : h("div", { class: "empty" }, "Waiting for the first run to finish…")));
  }

  async function cancel() {
    if (!confirm("Cancel the running experiment?\n\nThe run in flight is recorded as interrupted. Everything recorded so far is kept and the session can be resumed.")) return;
    try { state.current = await api.post("/api/live/runs/current/cancel"); } catch (error) { state.notice.experiment = { kind: "bad", text: error.message }; }
    drawRun();
  }

  let polling = false;
  async function follow() {
    if (polling) return;
    polling = true;
    try {
      while (root.isConnected) {
        state.current = await api.get("/api/live/runs/current");
        drawRun();
        if (!running()) break;
        await new Promise((resolve) => setTimeout(resolve, 1000));
      }
    } finally {
      polling = false;
    }
    if (root.isConnected) { await loadSessions(); drawExperiment(); }
  }

  // ---------------------------------------------------------------- sessions

  async function loadSessions() {
    try { state.sessions = await api.get("/api/live/sessions"); } catch (error) { state.notice.sessions = { kind: "bad", text: error.message }; }
    drawSessions();
  }

  async function open(name) {
    try { state.opened = await api.get(`/api/live/sessions/${encodeURIComponent(name)}`); } catch (error) { state.notice.sessions = { kind: "bad", text: error.message }; }
    drawSessions();
    const target = cards.sessions.querySelector(".live-detail");
    if (target) target.scrollIntoView({ block: "nearest" });
  }

  function load(session) {
    const q = session.request;
    state.form = { ...DEFAULTS, ...Object.fromEntries(Object.entries(q).filter(([, v]) => v !== null && v !== undefined)),
      methods: q.methods || [...options.methods], experimentId: `${q.provider === "mock" ? "rehearsal" : "live"}-${stamp()}` };
    state.plan = null; state.confirmed = false; remember();
    state.notice.experiment = { kind: "", text: `Settings of “${session.name}” loaded under a new name. Plan and start to repeat it.` };
    drawExperiment();
    cards.experiment.scrollIntoView({ block: "start" });
  }

  async function resume(session) {
    const live = session.provider === "live";
    const remaining = session.plannedRuns - session.recordedRuns;
    if (!confirm(`Resume “${session.name}”?\n\n${remaining > 0 ? `About ${remaining} run(s) are missing. ` : ""}Recorded runs are not repeated; calls and tokens already used count towards its experiment budget.` +
      (live ? `\n\nThis sends requests to ${session.model} and is billed.` : ""))) return;
    try {
      state.current = await api.post(`/api/live/sessions/${encodeURIComponent(session.name)}/resume`, { confirm: true });
      state.notice.sessions = null;
      follow();
    } catch (error) {
      state.notice.sessions = { kind: "bad", text: error.message };
    }
    drawRun(); drawSessions();
  }

  const pct = (x) => (x === null || x === undefined ? "n/a" : `${(x * 100).toFixed(1)}%`);

  function detail(s) {
    return h("div", { class: "live-detail" },
      h("div", { class: "ed-cardhead" }, h("h3", {}, s.name, h("span", { class: "muted" }, ` · ${s.provider}${s.model ? " · " + s.model : ""}`)),
        h("button", { class: "ghost", onclick: () => { state.opened = null; drawSessions(); } }, "Close")),
      s.summary ? [
        h("div", { class: `banner ${s.provider === "live" ? "" : "warn"}` }, s.summary.notice),
        h("div", { class: "table-wrap" }, h("table", { class: "compact" },
          h("thead", {}, h("tr", {}, h("th", {}, "Arm"), h("th", { class: "num" }, "Runs"), h("th", { class: "num" }, "Merged"), h("th", { class: "num" }, "Converged"),
            h("th", { class: "num" }, "Coverage"), h("th", { class: "num" }, "Recall"), h("th", { class: "num" }, "Precision"), h("th", { class: "num" }, "Calls"), h("th", { class: "num" }, "Est. input tokens"))),
          h("tbody", {}, s.summary.methods.map((m) => h("tr", {}, h("td", { class: "mono" }, m.method), h("td", { class: "num" }, fmt.int(m.runs)), h("td", { class: "num" }, fmt.int(m.merged)),
            h("td", { class: "num" }, fmt.int(m.converged)), h("td", { class: "num" }, pct(m.candidateCoverage)), h("td", { class: "num" }, pct(m.detectionCombined && m.detectionCombined.recall)),
            h("td", { class: "num" }, pct(m.detectionCombined && m.detectionCombined.precision)), h("td", { class: "num" }, fmt.int(m.calls)), h("td", { class: "num" }, fmt.int(m.estimatedInputTokens))))))),
        phaseTrace(s.summary.methods),
      ] : h("div", { class: "empty" }, "No run has been recorded in this session yet."),
      s.runs && s.runs.length ? [h("h3", { style: "margin-top:14px" }, "Runs"), runTable(s.runs)] : null,
      h("p", { class: "muted small" }, `Files (runs.jsonl, calls.jsonl, summary.json, metrics.csv, …): ${state.connection.resultsRoot}/${s.name}. The CLI reads the same directory: benchmark report, benchmark table.`));
  }

  /** Calls and estimated input per phase and arm: where a run's requests went. */
  function phaseTrace(methods) {
    const rows = methods.flatMap((m) => (m.phases || []).map((p) => ({ method: m.method, ...p })));
    if (rows.length === 0) return null;
    return [h("h3", { style: "margin-top:14px" }, "Phase trace"),
      h("div", { class: "table-wrap" }, h("table", { class: "compact" },
        h("thead", {}, h("tr", {}, h("th", {}, "Arm"), h("th", {}, "Phase"), h("th", { class: "num" }, "Calls"), h("th", { class: "num" }, "Retries"), h("th", { class: "num" }, "Failed"),
          h("th", { class: "num" }, "Not sent (budget)"), h("th", { class: "num" }, "Est. input"), h("th", { class: "num" }, "Reported input"), h("th", { class: "num" }, "Reported output"))),
        h("tbody", {}, rows.map((r) => h("tr", {}, h("td", { class: "mono" }, r.method), h("td", {}, r.phase), h("td", { class: "num" }, fmt.int(r.calls)), h("td", { class: "num" }, fmt.int(r.retries)),
          h("td", { class: "num" }, fmt.int(r.failed)), h("td", { class: "num" }, fmt.int(r.notSentForBudget)), h("td", { class: "num" }, fmt.int(r.estimatedInputTokens)),
          h("td", { class: "num" }, r.reportedInputTokens === null || r.reportedInputTokens === undefined ? "n/a" : fmt.int(r.reportedInputTokens)),
          h("td", { class: "num" }, r.reportedOutputTokens === null || r.reportedOutputTokens === undefined ? "n/a" : fmt.int(r.reportedOutputTokens))))))),
      h("p", { class: "muted small" }, "DISCOVERY and RETRIEVAL occur only in the arms that have those stages. Estimates are characters / 4; “n/a” means the provider reported nothing — never zero.")];
  }

  function drawSessions() {
    cards.sessions.replaceChildren(h("div", { class: "card" },
      h("div", { class: "ed-cardhead" }, h("h2", {}, "4 · Sessions", h("span", { class: "count" }, `${state.sessions.length} in ${state.connection.resultsRoot}`)),
        h("button", { class: "ghost", onclick: loadSessions }, "Refresh")),
      banner("sessions"),
      state.sessions.length === 0 ? h("div", { class: "empty" }, "No session yet. Every run started here is stored as one — append-only, never overwritten.")
        : h("div", { class: "table-wrap" }, h("table", {},
            h("thead", {}, h("tr", {}, h("th", {}, "Session"), h("th", {}, "Provider"), h("th", { class: "num" }, "Runs"), h("th", {}, "Outcome"), h("th", { class: "num" }, "Calls"),
              h("th", { class: "num" }, "Tokens"), h("th", {}, "Last change"), h("th", {}, ""))),
            h("tbody", {}, state.sessions.map((s) => h("tr", {},
              h("td", {}, h("span", { class: "mono" }, s.name), s.running ? [" ", badge("running", "accent")] : null),
              h("td", {}, s.provider === "live" ? badge(`live · ${s.model}`, "accent") : badge(s.provider)),
              h("td", { class: "num" }, `${fmt.int(s.recordedRuns)}${s.plannedRuns ? " / " + fmt.int(s.plannedRuns) : ""}`),
              h("td", {}, h("div", { class: "row tight" }, Object.entries(s.executions).map(([execution, count]) => executionBadge(execution, `${execution} ${count}`)))),
              h("td", { class: "num" }, fmt.int(s.calls)),
              h("td", { class: "num" }, fmt.int(s.inputTokens + s.outputTokens)),
              h("td", { class: "muted small" }, new Date(s.lastWrite).toLocaleString()),
              h("td", {}, h("div", { class: "row tight" },
                h("button", { class: "ghost", onclick: () => open(s.name) }, "Open"),
                s.request ? h("button", { class: "ghost", title: "Load these settings into the form under a new name", onclick: () => load(s) }, "Run again") : null,
                s.canResume ? h("button", { class: "ghost", disabled: running(), title: "Continue this session: recorded runs are not repeated", onclick: () => resume(s) }, "Resume") : null))))))),
      state.opened ? detail(state.opened) : null));
  }

  drawConnection(); drawExperiment();
  try {
    state.current = await api.get("/api/live/runs/current");
  } catch (error) {
    root.append(errorBanner(error));
  }
  drawRun();
  await loadSessions();
  if (running()) follow();
}
