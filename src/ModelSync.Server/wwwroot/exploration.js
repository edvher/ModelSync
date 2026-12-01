// ModelSync frontend — the state-space page.
//
// Shows a bounded exploration of the synchronization state space, complete within its depth bound
// (GET /api/exploration/graph), lets you walk through it state by state — every
// replica with its tombstones, the pending conflicts, the enabled actions — and
// runs the oracle on one state or on all of them (POST /api/exploration/check…).
// The graph is drawn on a canvas so that spaces with tens of thousands of
// transitions stay responsive; the selected state is shown as DOM next to it.

import { h, api, fmt, badge, pageHead, field, select, loading, errorBanner, route, tile } from "./ui.js";

const KINDS = {
  InSync: { text: "in sync", badge: "good", token: "--good", note: "every branch sits on the public head" },
  Diverged: { text: "diverged", badge: "accent", token: "--series-1", note: "a branch is ahead or behind, without conflict" },
  Conflicted: { text: "conflicted", badge: "warn", token: "--series-2", note: "a pending update would meet a conflict" },
};

const css = (token) => getComputedStyle(document.documentElement).getPropertyValue(token).trim();

export async function explorationView(view) {
  const params = route.params;
  const catalog = await api.get("/api/exploration/scenarios");
  const scenario = catalog.scenarios.find((s) => s.name === params.scenario) || catalog.scenarios[0];
  const depth = Math.min(scenario.maxDepth, Math.max(1, Number(params.depth) || scenario.defaultDepth));
  const query = `scenario=${scenario.name}&depth=${depth}`;
  const graph = await api.get(`/api/exploration/graph?${query}`);

  const nodes = new Map(graph.nodes.map((n) => [n.id, n]));
  const page = { selected: nodes.has(params.node) ? params.node : graph.nodes[0].id, filter: params.filter || "all", verdict: null, path: [] };
  const go = (patch) => route.set("exploration", { scenario: scenario.name, depth, ...patch });

  // Selecting a state updates the page in place; the hash is rewritten without a reload so
  // that a state can be bookmarked and the canvas does not have to be rebuilt.
  const remember = () => history.replaceState(null, "",
    `#/exploration?scenario=${scenario.name}&depth=${depth}&node=${page.selected}${page.filter !== "all" ? `&filter=${page.filter}` : ""}`);

  const runAll = h("button", {}, "Run all checks");
  view.append(pageHead("State space",
    "Every state the two private workspaces and the public branch can reach within the depth bound, by every enabled edit, commit and update. " +
    "Walk through it state by state, and let the oracle check each one: from there, does a full synchronization round bring every replica to the same model — tombstones included?",
    field("Scenario", select(catalog.scenarios.map((s) => [s.name, `${s.name} — ${s.summary}`]), scenario.name, (value) => route.set("exploration", { scenario: value }))),
    field("Depth", select(Array.from({ length: scenario.maxDepth }, (_, i) => i + 1), depth, (value) => go({ depth: value }))),
    runAll));

  if (graph.truncated) {
    view.append(h("div", { class: "banner warn" }, h("strong", {}, "Truncated. "),
      `The exploration stopped at the expansion cap (${fmt.int(graph.expansionCap)} states expanded) before the depth bound was exhausted. ` +
      "What is shown is a part of the space; a lower depth gives a complete one."));
  }

  const s = graph.stats;
  const checkTile = h("div", { class: "tile" }, h("div", { class: "label" }, "Oracle"), h("div", { class: "value" }, "–"), h("div", { class: "note" }, "not run on all states yet"));
  view.append(h("div", { class: "tiles" },
    tile("States", fmt.int(s.states), `${fmt.int(s.reachedByMultiplePaths)} reached by more than one path`),
    tile("Transitions", fmt.int(s.transitions), `explored in ${fmt.int(graph.exploreMilliseconds)} ms`),
    tile("In sync", fmt.int(s.inSync)),
    tile("Diverged", fmt.int(s.diverged)),
    tile("Conflicted", fmt.int(s.conflicted)),
    tile("Frontier", fmt.int(s.frontier), "reached at the depth bound; successors not enumerated"),
    checkTile));

  // ---------------------------------------------------------------- graph card
  const canvasHost = h("div", { class: "scroll-x" });
  const filterSelect = select([["all", "All states"], ["InSync", "In sync"], ["Diverged", "Diverged"], ["Conflicted", "Conflicted"], ["frontier", "Frontier"], ["failed", "Failed a check"]],
    page.filter, (value) => { page.filter = value; remember(); draw(); });
  view.append(h("div", { class: "card" },
    h("div", { class: "row" },
      h("div", {}, h("div", { class: "chart-title" }, `${graph.scenario}, depth ${graph.depth}`), h("div", { class: "chart-sub" }, graph.description)),
      h("span", { class: "spacer" }),
      field("Highlight", filterSelect),
      h("a", { class: "small", href: `/api/exploration/export?${query}&format=dot`, download: `state-space-${scenario.name}-d${depth}.dot` }, "DOT"),
      h("a", { class: "small", href: `/api/exploration/export?${query}&format=mermaid`, download: `state-space-${scenario.name}-d${depth}.mmd` }, "Mermaid"),
      h("a", { class: "small", href: `/api/exploration/export?${query}&format=verdict`, download: `state-space-${scenario.name}-d${depth}.verdict.json` }, "Verdict JSON")),
    h("div", { class: "legend" },
      Object.values(KINDS).map((k) => h("span", {}, h("span", { class: "swatch square", style: `background:var(${k.token})` }), `${k.text} — ${k.note}`)),
      h("span", {}, h("span", { class: "swatch square", style: "background:transparent;border:2px solid var(--critical)" }), "failed a check"),
      h("span", {}, h("span", { class: "swatch square", style: "background:var(--neutral-mark);opacity:.45" }), "frontier (paler)"),
      h("span", {}, "columns = number of actions from the start · click a state")),
    canvasHost,
    s.categories.length ? h("div", { class: "row small muted", style: "margin-top:8px" }, "Conflicts met in this space:",
      s.severities.map((x) => badge(x)), s.mergeTypes.map((x) => badge(x.toUpperCase())), s.categories.map((x) => badge(x))) : null));

  // Layout: one block of columns per depth; inside a block the states fill a grid, grouped by kind.
  const byDepth = [];
  for (const n of graph.nodes) (byDepth[n.depth] ||= []).push(n);
  const kindOrder = { InSync: 0, Conflicted: 1, Diverged: 2 };
  byDepth.forEach((layer) => layer.sort((a, b) => kindOrder[a.kind] - kindOrder[b.kind] || Number(a.id.slice(1)) - Number(b.id.slice(1))));
  const top = 26, height = 430, gap = 18;
  const available = Math.max(700, (document.getElementById("view").clientWidth || 1100) - 44);
  let cell = 3;
  for (const candidate of [22, 18, 14, 11, 9, 7, 5, 4, 3]) {
    const rows = Math.floor((height - top) / candidate);
    const width = byDepth.reduce((sum, layer) => sum + Math.ceil(layer.length / rows) * candidate + gap, 0);
    cell = candidate;
    if (width <= available) break;
  }
  const rows = Math.floor((height - top) / cell);
  const position = new Map();
  const blocks = [];
  // A small space is spread over the available width so that its edges can be followed.
  const used = byDepth.reduce((sum, layer) => sum + Math.ceil(layer.length / rows) * cell, 0);
  const spread = Math.min(170, Math.max(gap, Math.floor((available - used - 20) / Math.max(1, byDepth.length - 1))));
  let cursor = 10;
  byDepth.forEach((layer, d) => {
    const columns = Math.ceil(layer.length / rows);
    blocks.push({ x: cursor, width: columns * cell + spread - gap, depth: d, count: layer.length });
    layer.forEach((n, i) => position.set(n.id, { x: cursor + Math.floor(i / rows) * cell + cell / 2, y: top + (i % rows) * cell + cell / 2 }));
    cursor += columns * cell + spread;
  });
  const width = Math.max(available, cursor - spread + 20);
  const ratio = window.devicePixelRatio || 1;
  const canvas = h("canvas", { width: width * ratio, height: height * ratio, style: `width:${width}px;height:${height}px;cursor:pointer` });
  canvasHost.append(canvas);
  const context = canvas.getContext("2d");
  const outgoing = new Map(), incoming = new Map();
  for (const t of graph.transitions) {
    (outgoing.get(t.from) || outgoing.set(t.from, []).get(t.from)).push(t);
    (incoming.get(t.to) || incoming.set(t.to, []).get(t.to)).push(t);
  }
  const drawAllEdges = graph.transitions.length <= 3000;

  function draw() {
    const color = { InSync: css("--good"), Diverged: css("--series-1"), Conflicted: css("--series-2") };
    const text = css("--text-2"), critical = css("--critical"), strong = css("--text"), line = css("--neutral-mark");
    context.setTransform(ratio, 0, 0, ratio, 0, 0);
    context.clearRect(0, 0, width, height);
    context.font = "11px system-ui, sans-serif";
    context.fillStyle = text;
    for (const block of blocks) context.fillText(block.width >= 30 ? `${block.depth} · ${block.count}` : `${block.depth}`, block.x, 12);

    const edge = (t, stroke, lineWidth, alpha) => {
      const a = position.get(t.from), b = position.get(t.to);
      context.globalAlpha = alpha; context.strokeStyle = stroke; context.lineWidth = lineWidth;
      context.beginPath(); context.moveTo(a.x, a.y);
      if (a.x === b.x) context.quadraticCurveTo(a.x + cell, (a.y + b.y) / 2, b.x, b.y); else context.lineTo(b.x, b.y);
      context.stroke();
    };
    if (drawAllEdges) for (const t of graph.transitions) edge(t, line, 1, graph.transitions.length > 800 ? 0.18 : 0.4);
    for (const t of outgoing.get(page.selected) || []) edge(t, strong, 1.2, 0.55);
    for (const t of incoming.get(page.selected) || []) edge(t, strong, 1.2, 0.3);
    for (let i = 1; i < page.path.length; i++) edge({ from: page.path[i - 1], to: page.path[i] }, strong, 2.4, 0.95);
    context.globalAlpha = 1;

    const size = Math.max(2, cell - (cell >= 9 ? 4 : cell >= 5 ? 2 : 1));
    const matches = (n) => page.filter === "all" || n.kind === page.filter || (page.filter === "frontier" && !n.expanded) ||
      (page.filter === "failed" && page.verdict && page.verdict.passedByNode[n.id] === false);
    for (const n of graph.nodes) {
      const p = position.get(n.id);
      context.globalAlpha = (matches(n) ? 1 : 0.12) * (n.expanded ? 1 : 0.5);
      context.fillStyle = color[n.kind];
      // Shape as well as colour: conflicted states are diamonds where there is room for it.
      if (n.kind === "Conflicted" && cell >= 9) {
        context.beginPath(); context.moveTo(p.x, p.y - size / 2 - 1); context.lineTo(p.x + size / 2 + 1, p.y);
        context.lineTo(p.x, p.y + size / 2 + 1); context.lineTo(p.x - size / 2 - 1, p.y); context.closePath(); context.fill();
      } else if (n.kind === "InSync" && cell >= 9) {
        context.beginPath(); context.arc(p.x, p.y, size / 2 + 0.5, 0, 2 * Math.PI); context.fill();
      } else {
        context.fillRect(p.x - size / 2, p.y - size / 2, size, size);
      }
      if (page.verdict && page.verdict.passedByNode[n.id] === false) {
        context.globalAlpha = 1; context.strokeStyle = critical; context.lineWidth = 2;
        context.strokeRect(p.x - size / 2 - 2, p.y - size / 2 - 2, size + 4, size + 4);
      }
    }
    context.globalAlpha = 1;
    const sel = position.get(page.selected);
    context.strokeStyle = strong; context.lineWidth = 2;
    context.beginPath(); context.arc(sel.x, sel.y, Math.max(6, size / 2 + 4), 0, 2 * Math.PI); context.stroke();
  }

  const nearest = (event) => {
    const rect = canvas.getBoundingClientRect();
    const x = event.clientX - rect.left, y = event.clientY - rect.top;
    let best = null, distance = Math.max(cell, 8) ** 2;
    for (const n of graph.nodes) {
      const p = position.get(n.id);
      const d = (p.x - x) ** 2 + (p.y - y) ** 2;
      if (d < distance) { distance = d; best = n; }
    }
    return best;
  };
  const tip = document.getElementById("tooltip");
  canvas.addEventListener("mousemove", (event) => {
    const n = nearest(event);
    tip.hidden = !n;
    if (!n) return;
    tip.textContent = `${n.id} · ${KINDS[n.kind].text}${n.expanded ? "" : " · frontier"} · depth ${n.depth}\n${n.label}`;
    tip.style.left = `${Math.min(event.clientX + 14, window.innerWidth - tip.getBoundingClientRect().width - 8)}px`;
    tip.style.top = `${event.clientY + 14}px`;
  });
  canvas.addEventListener("mouseleave", () => { tip.hidden = true; });
  canvas.addEventListener("click", (event) => { const n = nearest(event); if (n) selectState(n.id); });

  // ---------------------------------------------------------------- selected state
  const detail = h("div", {});
  const allResult = h("div", {});
  view.append(allResult, detail);

  const stateLink = (n, text) => h("button", { class: "link mono", onclick: () => selectState(n.id), title: n.label },
    h("span", { class: "swatch square", style: `background:var(${KINDS[n.kind].token});margin-right:5px` }), text || n.id);

  let token = 0;
  async function selectState(id) {
    page.selected = id;
    remember();
    const mine = ++token;
    const [state, check] = await Promise.all([
      api.get(`/api/exploration/state?${query}&node=${id}`),
      api.post(`/api/exploration/check?${query}&node=${id}`),
    ]);
    if (mine !== token) return;
    page.path = state.path.map((step) => step.node.id);
    draw();
    detail.replaceChildren(renderState(state, check));
  }

  function renderState(state, check) {
    const n = state.node, snapshot = state.snapshot, verdict = check.verdict;
    const index = state.path.length - 1;
    const publicReplica = snapshot.workspaces[0];

    const pathCard = h("div", { class: "card" },
      h("div", { class: "row" },
        h("div", { class: "chart-title" }, `State ${n.id}`), badge(KINDS[n.kind].text, KINDS[n.kind].badge),
        n.expanded ? null : badge("frontier"), verdict.passed ? badge("all checks pass", "good") : badge(`${check.failedChecks.length} check(s) failed`, "bad"),
        h("span", { class: "spacer" }),
        h("button", { class: "ghost", disabled: index === 0, onclick: () => selectState(state.path[index - 1].node.id) }, "◀ Step back"),
        h("button", { class: "ghost", onclick: () => selectState(graph.nodes[0].id) }, "Start")),
      h("div", { class: "mono", style: "margin:6px 0 10px" }, n.label),
      h("div", { class: "chart-sub" }, index === 0 ? "This is the start state: the base model, published, with both workspaces on it."
        : `Shortest path from the start — ${index} action(s). Click a state to go back to it.`),
      h("div", { class: "xpath" }, state.path.map((step, i) => [
        step.action ? h("span", { class: "xaction" }, `— ${step.action} →`) : null,
        i === index ? h("span", { class: "xhere mono" }, step.node.id) : stateLink(step.node)])));

    const replicas = h("div", { class: "grid three" }, snapshot.workspaces.map((w) => {
      const isPublic = w.workspace === "P";
      return h("div", { class: "card" },
        h("div", { class: "row" },
          h("div", { class: "chart-title" }, isPublic ? "Public" : `Workspace ${w.workspace}`),
          h("span", { class: "spacer" }),
          isPublic ? null : w.ahead === 0 && w.behind === 0 ? badge("on the public head", "good") : badge(`ahead ${w.ahead} · behind ${w.behind}`, w.behind > 0 ? "warn" : "accent")),
        h("div", { class: "chart-sub" }, `${fmt.int(w.operations)} operation(s) in this branch`),
        w.elements.length === 0 ? h("div", { class: "empty" }, "No element.") : w.elements.map((e) => {
          const reference = publicReplica.elements.find((x) => x.id === e.id);
          const differs = !isPublic && (!reference || reference.alive !== e.alive);
          return h("div", { class: `element ${e.alive ? "" : "removed"}`, style: "margin-bottom:8px" },
            h("div", { class: "head" }, h("span", { class: "eid" }, e.id),
              e.alive ? badge("alive", differs ? "warn" : "good") : badge("deleted (tombstone)", "bad")),
            e.properties.length === 0 ? h("div", { class: "muted small" }, "no property") : h("dl", {}, e.properties.map((p) => {
              const other = reference && reference.properties.find((x) => x.name === p.name);
              const changed = !isPublic && JSON.stringify(other || null) !== JSON.stringify(p);
              return [h("dt", {}, `${p.name} · ${p.cardinality === "UnorderedSet" ? "set" : p.cardinality.toLowerCase()}`),
                h("dd", { class: changed ? "diff" : "" }, renderValue(p))];
            })));
        }));
    }));

    const conflicts = h("div", { class: "card" },
      h("div", { class: "chart-title" }, "Pending conflicts"),
      h("div", { class: "chart-sub" }, "What the native detector reports between each private workspace and the public branch, before anyone updates."),
      snapshot.conflicts.length === 0 ? h("div", { class: "empty" }, "None.") : h("div", { class: "table-wrap" }, h("table", { class: "compact" },
        h("thead", {}, h("tr", {}, ["Workspace", "Severity", "Type", "Category", "Policy", "Needs a winner", "Public operation", "Workspace operation"].map((x) => h("th", {}, x)))),
        h("tbody", {}, snapshot.conflicts.map((c) => h("tr", {},
          h("td", {}, c.workspace), h("td", {}, badge(c.severity, c.severity === "Real" ? "warn" : "")), h("td", {}, c.mergeType.toUpperCase()),
          h("td", {}, c.category), h("td", {}, c.policy), h("td", {}, c.requiresResolution ? "yes" : "no"),
          h("td", { class: "mono" }, c.publicOperation), h("td", { class: "mono" }, c.workspaceOperation)))))));

    const actions = h("div", { class: "card" },
      h("div", { class: "chart-title" }, "Next actions"),
      h("div", { class: "chart-sub" }, n.expanded ? "Every action enabled in this state, and the state it leads to."
        : "This state was reached at the depth bound. Its enabled actions are listed, but their targets are outside the explored space — raise the depth to follow them."),
      n.expanded
        ? h("div", { class: "xactions" }, state.outgoing.map((o) => h("div", { class: "row" },
          h("button", { class: "secondary", onclick: () => selectState(o.node.id) }, o.action), h("span", { class: "muted" }, "→"), stateLink(o.node),
          h("span", { class: "mono muted small" }, o.node.label))))
        : h("div", { class: "row" }, snapshot.enabledActions.map((a) => badge(a))),
      state.incoming.length ? [h("div", { class: "chart-title", style: "margin-top:14px" }, `Reached from ${state.incoming.length} state(s)`),
        h("div", { class: "row small" }, state.incoming.slice(0, 40).map((i) => h("span", {}, stateLink(i.node), h("span", { class: "muted" }, ` ${i.action}`))),
          state.incoming.length > 40 ? h("span", { class: "muted" }, `… ${state.incoming.length - 40} more`) : null)] : null);

    const mark = (passed) => h("span", { class: passed ? "xpass" : "xfail" }, passed ? "✓ pass" : "✗ FAIL");
    const describe = Object.fromEntries(catalog.invariants.map((i) => [i.id, i.description]));
    const checksTable = (checks) => h("table", { class: "compact" }, h("tbody", {}, checks.map((c) => h("tr", {},
      h("td", {}, mark(c.passed)), h("td", { class: "mono" }, c.id),
      h("td", { style: "white-space:normal" }, describe[c.id] || "", c.detail ? h("div", { class: c.passed ? "muted small" : "small xfail" }, c.detail) : null)))));
    const oracle = h("div", { class: "card" },
      h("div", { class: "row" }, h("div", { class: "chart-title" }, "Oracle on this state"), verdict.passed ? badge("pass", "good") : badge("FAIL", "bad")),
      h("div", { class: "chart-sub" }, "Checked by replaying the path above into fresh services. First the state as it stands, then a full synchronization round under each winner strategy."),
      checksTable(verdict.stateChecks),
      h("div", { class: "grid two", style: "margin-top:12px" }, verdict.strategies.map((sv) => h("div", {},
        h("div", { class: "row" }, h("strong", {}, sv.strategy === "ChildWins" ? "Workspace wins (ChildWins)" : "Public wins (ParentWins)"),
          sv.passed ? badge("pass", "good") : badge("FAIL", "bad"), sv.winnerNeeded ? badge("a winner was needed", "warn") : null),
        h("ol", { class: "small muted", style: "margin:6px 0 8px;padding-left:18px" }, sv.steps.map((step) => h("li", {}, step))),
        checksTable(sv.checks),
        sv.converged ? h("div", { class: "small", style: "margin-top:8px" }, h("span", { class: "muted" }, "Converged model: "),
          sv.converged.elements.map((e) => h("span", { class: "mono" }, `${e.alive ? "" : "×"}${e.id}(`,
            e.properties.map((p, i) => [i ? " " : "", `${p.name}=`, renderValue(p)]), ") "))) : null))));

    return h("div", {}, pathCard, replicas, h("div", { class: "grid two" }, conflicts, actions), oracle);
  }

  // A list is shown as its whole chain: tombstoned items struck through, because they still anchor inserts.
  function renderValue(p) {
    if (p.cardinality === "List") {
      return h("span", {}, "[", (p.list || []).map((item, i) => [i ? " " : "",
        h("span", { class: item.deleted ? "xdead" : "", title: item.deleted ? "tombstone: removed, still an anchor" : "" }, item.deleted ? `†${item.itemId}` : item.itemId)]), "]");
    }
    if (p.cardinality === "UnorderedSet") return `{${(p.set || []).join(", ")}}`;
    if (p.cardinality === "Map") return `{${Object.entries(p.map || {}).map(([k, v]) => `${k}=${v}`).join(", ")}}`;
    return p.single === null || p.single === undefined ? "∅ (unset)" : p.single;
  }

  // ---------------------------------------------------------------- all states
  function showVerdict(v) {
    page.verdict = v;
    const value = checkTile.querySelector(".value"), note = checkTile.querySelector(".note");
    value.textContent = `${fmt.int(v.statesPassed)} / ${fmt.int(v.states)}`;
    note.textContent = v.statesFailed === 0 ? `all states pass · ${fmt.int(v.checksRun)} checks in ${fmt.int(v.checkMilliseconds)} ms` : `${fmt.int(v.statesFailed)} state(s) FAILED`;
    const ids = catalog.invariants.map((i) => i.id);
    allResult.replaceChildren(h("div", { class: "card" },
      h("div", { class: "row" }, h("div", { class: "chart-title" }, "Oracle on all states"),
        v.statesFailed === 0 ? badge(`${fmt.int(v.states)} states pass`, "good") : badge(`${fmt.int(v.statesFailed)} of ${fmt.int(v.states)} states FAIL`, "bad"),
        v.truncated ? badge("space truncated", "warn") : badge("space complete within the depth bound"),
        h("span", { class: "spacer" }), h("span", { class: "muted small" }, `${fmt.int(v.checksRun)} checks · ${fmt.int(v.checkMilliseconds)} ms`)),
      h("div", { class: "chart-sub" }, `Every one of the ${fmt.int(v.states)} states was replayed from its path and checked, frontier states included (${fmt.int(v.frontierStates)}); two synchronization rounds per state.`),
      h("div", { class: "table-wrap" }, h("table", { class: "compact" },
        h("thead", {}, h("tr", {}, h("th", {}, "Invariant"), h("th", {}, "Scope"), h("th", {}, "What must hold"), h("th", { class: "num" }, "Passed"), h("th", { class: "num" }, "Failed"))),
        h("tbody", {}, ids.map((id) => {
          const meta = catalog.invariants.find((i) => i.id === id);
          const failed = v.checksFailed[id] || 0;
          return h("tr", {}, h("td", { class: "mono" }, id), h("td", {}, meta.scope), h("td", { style: "white-space:normal" }, meta.description),
            h("td", { class: "num" }, fmt.int(v.checksPassed[id] || 0)), h("td", { class: "num" }, failed ? h("span", { class: "xfail" }, fmt.int(failed)) : "0"));
        })))),
      v.failures.length ? [h("div", { class: "chart-title", style: "margin-top:14px" }, "Failing states"),
        h("div", { class: "table-wrap" }, h("table", { class: "compact" },
          h("thead", {}, h("tr", {}, h("th", {}, "State"), h("th", {}, "Path"), h("th", {}, "Failed checks"))),
          h("tbody", {}, v.failures.slice(0, 200).map((f) => h("tr", {},
            h("td", {}, stateLink(nodes.get(f.nodeId))), h("td", { class: "mono", style: "white-space:normal" }, f.path.join(" → ") || "(start)"),
            h("td", { style: "white-space:normal" }, f.details.map((d) => h("div", { class: "small" }, d))))))))] : null));
    draw();
  }

  runAll.addEventListener("click", async () => {
    runAll.disabled = true;
    runAll.textContent = "Checking…";
    try {
      showVerdict(await api.post(`/api/exploration/check-all?${query}`));
    } catch (error) {
      allResult.replaceChildren(errorBanner(error));
    }
    runAll.disabled = false;
    runAll.textContent = "Run all checks";
  });

  detail.append(loading("Loading the state…"));
  draw();
  // A verdict computed earlier for this space is shown again without asking.
  if (graph.checkedAll) showVerdict(await api.post(`/api/exploration/check-all?${query}`));
  await selectState(page.selected);
}
