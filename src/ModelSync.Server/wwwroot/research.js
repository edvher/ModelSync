// ModelSync frontend — research views: the merge workbench for live
// workspaces, the pipeline lab (one case, every intermediate artifact) and
// the offline benchmark with its charts.

import { h, api, fmt, badge, pageHead, field, select, opList, hover, route, hooks, seriesColor, tile, errorBanner } from "./ui.js";

const METHOD_HELP = {
  "operation-guided": "operations · native seeds + footprint/neighbourhood joins (proposed)",
  "static-only": "operations · native conflict seeds only (ablation)",
  "changed-only": "operations · one task with all changes, changed elements only",
  "operations-full": "operations · one task with the whole model",
  "state-scoped": "state differences · same joins, no recorded history",
  "state-full": "state differences · one task with the whole model",
  "deterministic": "no model · native update with a fixed policy",
};

const statusKind = (status) => {
  if (!status) return "";
  if (["ACCEPTED", "READY", "APPLIED", "MERGED", "Analyzed", "Ready", "FEASIBLE", "VERIFIED_OK", "PREVIEW", "ALREADY_APPLIED", "UP_TO_DATE"].includes(status)) return "good";
  if (["SEMANTIC_ABSTAIN", "UNVERIFIED", "UNRESOLVED", "InsufficientContext", "NOT_ANALYZED", "NOT_DECIDED", "NOT_MERGED"].includes(status)) return "warn";
  return "bad";
};

const kindBadge = (kind) => badge(kind, kind === "SEMANTIC" ? "accent" : "bad");

// ------------------------------------------------------------------ shared components

/**
 * The operation interaction graph: evidence units of both branches on the
 * outside, the model elements of their footprints in the middle. A line is a
 * footprint membership; an arc is a structural relation between elements.
 * Candidates are numbered (C1, C2, …) and coloured in fixed order.
 */
function interactionGraph(frozen) {
  const candidates = frozen.candidates;
  const candidateOfUnit = new Map();
  const candidateOfElement = new Map();
  candidates.forEach((candidate, index) => {
    [...candidate.left, ...candidate.right].forEach((id) => candidateOfUnit.set(id, index));
    candidate.pairs.forEach((pair) => pair.via.forEach((id) => { if (!candidateOfElement.has(id)) candidateOfElement.set(id, index); }));
  });

  const left = frozen.units.filter((u) => u.branch === "LEFT");
  const right = frozen.units.filter((u) => u.branch === "RIGHT");
  const involved = new Set(frozen.units.flatMap((u) => u.footprint));
  const nodes = frozen.nodes.filter((n) => involved.has(n.id))
    .sort((a, b) => (candidateOfElement.get(a.id) ?? 99) - (candidateOfElement.get(b.id) ?? 99) || a.id.localeCompare(b.id));
  const hidden = frozen.nodes.length - nodes.length;

  const rowH = 24, top = 34, colW = 330, midW = 190, gap = 90;
  const xLeft = 4, xMid = xLeft + colW + gap, xRight = xMid + midW + gap;
  const rows = Math.max(left.length, right.length, nodes.length, 1);
  const width = xRight + colW + 4, height = top + rows * rowH + 10;
  const yOf = (index, count) => top + index * rowH + ((rows - count) * rowH) / 2 + rowH / 2;
  const clip = (text, max) => (text.length > max ? text.slice(0, max - 1) + "…" : text);

  const svg = h("svg", { class: "igraph plot", viewBox: `0 0 ${width} ${height}`, role: "img", "aria-label": "Operation interaction graph" });
  svg.append(
    h("text", { class: "col", x: xLeft, y: 14 }, `Left · ${frozen.workspace} (${left.length})`),
    h("text", { class: "col", x: xMid, y: 14 }, `Elements in footprints (${nodes.length})`),
    h("text", { class: "col", x: xRight, y: 14 }, `Right · public (${right.length})`));

  const nodeY = new Map(nodes.map((n, i) => [n.id, yOf(i, nodes.length)]));
  const lines = [];

  // Structural relations among the shown elements.
  for (const edge of frozen.edges) {
    if (!nodeY.has(edge.source) || !nodeY.has(edge.target)) continue;
    const [y1, y2] = [nodeY.get(edge.source), nodeY.get(edge.target)];
    const bow = 14 + Math.min(40, Math.abs(y2 - y1) / 4);
    const path = h("path", { class: "structural", d: `M${xMid} ${y1} C${xMid - bow} ${y1}, ${xMid - bow} ${y2}, ${xMid} ${y2}` });
    svg.append(hover(path, `${edge.source} —${edge.relation}→ ${edge.target}\n${edge.kind} · seen in ${edge.snapshots.join(", ")}`));
  }

  const drawUnits = (units, x, anchorX, toMidX) => units.forEach((unit, index) => {
    const y = yOf(index, units.length);
    const candidate = candidateOfUnit.get(unit.id);
    for (const element of unit.footprint) {
      if (!nodeY.has(element)) continue;
      const line = h("path", { class: "fp", d: `M${anchorX} ${y} C${(anchorX + toMidX) / 2} ${y}, ${(anchorX + toMidX) / 2} ${nodeY.get(element)}, ${toMidX} ${nodeY.get(element)}` });
      lines.push({ unit: unit.id, element, line });
      svg.append(line);
    }
    const group = h("g", { class: "unit" },
      h("rect", { class: "box", x, y: y - 10, width: colW, height: 20 }),
      candidate !== undefined ? h("rect", { x, y: y - 10, width: 4, height: 20, fill: seriesColor(candidate) }) : null,
      h("text", { class: "label", x: x + 10, y: y + 4 }, clip(`${unit.id}  ${unit.text}`, 46)));
    group.addEventListener("mouseenter", () => lines.forEach((l) => l.line.classList.toggle("hot", l.unit === unit.id)));
    group.addEventListener("mouseleave", () => lines.forEach((l) => l.line.classList.remove("hot")));
    svg.append(hover(group, `${unit.id}${candidate !== undefined ? ` · candidate C${candidate + 1}` : " · in no candidate"}\n${unit.text}\nfootprint: ${unit.footprint.join(", ")}`));
  });
  drawUnits(left, xLeft, xLeft + colW, xMid);
  drawUnits(right, xRight, xRight, xMid + midW);

  nodes.forEach((node, index) => {
    const y = yOf(index, nodes.length);
    const candidate = candidateOfElement.get(node.id);
    const group = h("g", { class: "elem" },
      h("rect", { class: `box ${node.hub ? "hub" : ""}`, x: xMid, y: y - 10, width: midW, height: 20 }),
      candidate !== undefined ? h("rect", { x: xMid + midW - 4, y: y - 10, width: 4, height: 20, fill: seriesColor(candidate) }) : null,
      h("text", { class: "label", x: xMid + 8, y: y + 4 }, clip(`${node.id}${node.hub ? "  (hub)" : ""}`, 26)));
    group.addEventListener("mouseenter", () => lines.forEach((l) => l.line.classList.toggle("hot", l.element === node.id)));
    group.addEventListener("mouseleave", () => lines.forEach((l) => l.line.classList.remove("hot")));
    const presence = [node.inBase ? "base" : null, node.inLeft ? "left" : null, node.inRight ? "right" : null].filter(Boolean).join(", ") || "nowhere (deleted)";
    svg.append(hover(group, `${node.id}${node.name ? ` “${node.name}”` : ""} : ${node.type ?? "?"}\nalive in: ${presence}${node.hub ? "\nhub — never used to join candidates" : ""}${candidate !== undefined ? `\njoins candidate C${candidate + 1}` : ""}`));
  });

  return h("div", {},
    h("div", { class: "legend" },
      candidates.map((c, i) => h("span", {}, h("i", { class: "swatch square", style: `background:${seriesColor(i)}` }), `C${i + 1} · ${c.reasons.join(" + ")}`)),
      h("span", {}, "line = footprint membership · arc = structural relation · dashed box = hub"),
      hidden > 0 ? h("span", {}, `${hidden} element(s) outside every footprint are not drawn`) : null),
    h("div", { class: "scroll-x" }, svg));
}

/** Candidate list with context task, analysis outcome and (optionally) a "confirm" toggle for a person. */
function candidateCards(frozen, options = {}) {
  if (!frozen.candidates.length) {
    return h("div", { class: "empty" }, frozen.events.join(" · ") || "No candidate was selected.");
  }
  return frozen.candidates.map((candidate, index) => {
    const analysis = candidate.analysis;
    return h("div", { class: "group" },
      h("div", { class: "group-head" },
        h("i", { class: "swatch square", style: `background:${seriesColor(index)}` }),
        h("strong", {}, `C${index + 1}`), h("span", { class: "mono muted" }, candidate.id),
        candidate.reasons.map((reason) => badge(reason, reason === "STATIC" ? "bad" : "")),
        badge(`~${fmt.int(candidate.task.estimatedInputTokens)} tokens (estimate)`),
        badge(`context ${candidate.task.status}`, statusKind(candidate.task.status)),
        analysis ? badge(`analysis ${analysis.status}`, statusKind(analysis.status)) : null,
        h("span", { class: "spacer" }),
        options.onPromote ? h("label", { class: "check" },
          h("input", { type: "checkbox", checked: options.promoted.has(candidate.id), onchange: (e) => options.onPromote(candidate.id, e.target.checked) }),
          "I confirm this is a semantic conflict") : null),
      h("div", { class: "small muted" },
        `${candidate.left.length} left · ${candidate.right.length} right evidence unit(s) · ${candidate.elements.length} element(s) · `,
        `${candidate.task.omittedElements} model element(s) omitted`,
        candidate.task.externalReferences.length ? ` · references outside the task: ${candidate.task.externalReferences.join(", ")}` : ""),
      analysis && analysis.detail ? h("div", { class: "small" }, analysis.detail) : null,
      analysis && analysis.findings.length ? h("ul", { class: "small" }, analysis.findings.map((f) =>
        h("li", {}, badge(f.lexiconType), " ", `${f.leftOperationIds.join(", ")} × ${f.rightOperationIds.join(", ")} — ${f.rationale}`))) : null,
      h("details", {}, h("summary", {}, "Context payload sent to the analyst"),
        h("pre", { class: "json" }, JSON.stringify(candidate.task.payload, null, 2))));
  });
}

/** Decision groups with their host-generated plans; interactive when `onChoose` is given. */
function groupCards(groups, options = {}) {
  if (!groups.length) return h("div", { class: "empty" }, options.empty || "No decision is required.");
  return groups.map((group) => {
    const decided = options.choices ? options.choices[group.id] : group.decision?.decision;
    const choose = (side) => options.onChoose && options.onChoose(group.id, side);
    const plan = (p) => h("div", { class: `plan ${decided === p.side ? "chosen" : ""} ${p.feasible ? "" : "infeasible"}` },
      h("div", { class: "plan-head" }, h("span", {}, `${p.side} wins`), badge(p.status, statusKind(p.status))),
      h("div", { class: "small muted" }, `${p.rejectedOperationIds.length} losing effect(s) · ${p.preservedOperationCount} operation(s) untouched`),
      p.statusDetail ? h("div", { class: "small" }, p.statusDetail) : null,
      p.effects.length ? h("ul", {}, p.effects.map((effect) => h("li", {}, effect))) : h("div", { class: "small muted" }, "no resolution operations"),
      options.onChoose ? h("div", { class: "choose" },
        h("button", { class: decided === p.side ? "" : "secondary", disabled: !p.feasible, onclick: () => choose(p.side) }, decided === p.side ? "Chosen" : `Choose ${p.side}`)) : null);

    return h("div", { class: "group" },
      h("div", { class: "group-head" },
        kindBadge(group.kind), h("span", { class: "mono muted" }, group.id),
        group.mandatory ? badge("side choice required", "bad") : badge("may abstain", "accent"),
        group.decision ? [badge(`decision ${group.decision.decision ?? "–"}`), badge(group.decision.status, statusKind(group.decision.status))] : null),
      group.nativeConflicts.map((c) => h("div", { class: "small" }, badge(c.nativeType, "bad"), " ", h("span", { class: "mono" }, `${c.leftOperationId} × ${c.rightOperationId} on ${c.key}`))),
      group.findings.map((f) => h("div", { class: "small" }, badge(f.lexiconType, "accent"), " ", f.rationale)),
      group.decision?.detail ? h("div", { class: "small" }, group.decision.detail) : null,
      h("div", { class: "plans" },
        group.plans.map(plan),
        !group.mandatory ? h("div", { class: `plan ${decided === "ABSTAIN" ? "chosen" : ""}` },
          h("div", { class: "plan-head" }, h("span", {}, "ABSTAIN"), badge("keeps both", "warn")),
          h("div", { class: "small muted" }, "No resolution operations. Both effects are merged and the finding is recorded as unresolved."),
          options.onChoose ? h("div", { class: "choose" },
            h("button", { class: decided === "ABSTAIN" ? "" : "secondary", onclick: () => choose("ABSTAIN") }, decided === "ABSTAIN" ? "Chosen" : "Abstain")) : null) : null));
  });
}

function transactionCard(transaction, apply) {
  return h("div", { class: "card" },
    h("h2", {}, "Merge transaction"),
    h("div", { class: "row" },
      badge(`transaction ${transaction.status}`, statusKind(transaction.status)),
      apply ? badge(`publish ${apply.status}`, statusKind(apply.status)) : null,
      transaction.previewLogicalHash ? h("span", { class: "mono muted" }, `preview ${fmt.short(transaction.previewLogicalHash)}`) : null,
      transaction.unresolvedFindingIds.length ? badge(`${transaction.unresolvedFindingIds.length} unresolved finding(s)`, "warn") : null,
      transaction.operationalFallbackUsed ? badge("operational fallback used", "warn") : null),
    transaction.issues.length ? h("ul", { class: "small" }, transaction.issues.map((issue) => h("li", {}, issue))) : null,
    apply?.detail ? h("div", { class: "small" }, apply.detail) : null,
    h("h3", { style: "margin-top:10px" }, `Resolution operations appended (${transaction.operations.length})`),
    transaction.operations.length
      ? h("ul", { class: "oplist" }, transaction.operations.map((text, i) => h("li", {}, h("span", { class: "opid" }, `#${i + 1}`), h("span", {}, text))))
      : h("div", { class: "muted small" }, "None — the histories are merged as they are."));
}

// ------------------------------------------------------------------ merge workbench

const workbench = { workspace: null, promoted: new Set(), choices: {}, result: null };

export async function mergeView(view) {
  const overview = await api.get("/api/overview");
  const privates = overview.workspaces.filter((w) => !w.isPublic);
  const params = route.params;
  const workspace = params.workspace || (privates.find((w) => w.behind > 0) || privates[0] || {}).id;
  const radius = params.radius || "1";
  if (workbench.workspace !== workspace) Object.assign(workbench, { workspace, promoted: new Set(), choices: {}, result: null });

  view.append(pageHead("Merge workbench",
    "Merge a private workspace with the public branch, deciding conflict by conflict. You see what an analyst would see and choose between the same host-generated plans; the publish step is one atomic native transaction."));

  if (!workspace) {
    view.append(h("div", { class: "card" }, h("div", { class: "empty" }, "No private workspace yet. Load a demo scenario from the overview.")));
    return;
  }

  view.append(h("div", { class: "card toolbar" },
    field("Workspace (left)", select(privates.map((w) => [w.id, `${w.id} · ${w.ahead} ahead, ${w.behind} behind`]), workspace, (value) => route.set("merge", { workspace: value, radius }))),
    field("Radius", select(["0", "1", "2"], radius, (value) => route.set("merge", { workspace, radius: value }))),
    h("button", { class: "secondary", onclick: hooks.render }, "Re-freeze")));

  const query = new URLSearchParams({ radius, promote: [...workbench.promoted].join(",") });
  const session = await api.get(`/api/research/merge/${encodeURIComponent(workspace)}?${query}`);
  const frozen = session.frozen;

  if (workbench.result) {
    const r = workbench.result;
    view.append(h("div", { class: `banner ${statusKind(r.status)}` },
      h("strong", {}, `Result: ${r.status}. `), r.detail || "",
      r.status === "APPLIED" ? [" The workspace now contains the public changes and the resolutions. ",
        h("button", { class: "link", onclick: async () => { await api.post(`/api/workspaces/${encodeURIComponent(workspace)}/commit`); workbench.result = null; hooks.render(); } }, "Commit to the public branch")] : null));
    if (r.transaction) view.append(transactionCard(r.transaction, null));
  }

  if (session.upToDate) {
    view.append(h("div", { class: "banner good" }, h("strong", {}, "Nothing to merge. "), "This workspace already contains the public head."));
    return;
  }

  view.append(h("div", { class: "tiles" },
    tile("Your operations", fmt.int(frozen.leftOperations.length), "left · since the branching point"),
    tile("Public operations", fmt.int(frozen.rightOperations.length), "right · to be pulled in"),
    tile("Native conflicts", fmt.int(frozen.nativeConflicts.length), `${frozen.nativeConflicts.filter((c) => c.need === "MANDATORY").length} need a side choice`),
    tile("Candidates", fmt.int(frozen.candidates.length), "potential interactions, unconfirmed")));

  view.append(h("div", { class: "card" }, h("h2", {}, "Operation interaction graph"), interactionGraph(frozen)));

  const promote = (id, on) => {
    on ? workbench.promoted.add(id) : workbench.promoted.delete(id);
    workbench.result = null;
    hooks.render();
  };
  view.append(h("div", { class: "card" },
    h("h2", {}, "Candidates", h("span", { class: "count" }, frozen.candidates.length)),
    h("p", { class: "muted small" }, "A candidate is a place where both sides touched related model elements. It is not a conflict. If you judge one to be a semantic conflict, confirm it — it then gets LEFT / RIGHT / ABSTAIN plans below."),
    candidateCards(frozen, { promoted: workbench.promoted, onPromote: promote })));

  const choose = (group, side) => { workbench.choices[group] = side; workbench.result = null; hooks.render(); };
  const open = session.groups.filter((g) => !workbench.choices[g.id]);
  view.append(h("div", { class: "card" },
    h("h2", {}, "Decisions", h("span", { class: "count" }, session.groups.length)),
    session.automaticRepairs ? h("p", { class: "muted small" }, `${session.automaticRepairs} native list repair(s) need no decision and are applied automatically.`) : null,
    groupCards(session.groups, { choices: workbench.choices, onChoose: choose, empty: "No decision is required: the histories merge natively." }),
    h("div", { class: "row", style: "margin-top:12px" },
      h("button", { disabled: open.some((g) => g.mandatory), onclick: () => publish(false) }, "Publish merge"),
      h("button", { class: "secondary", onclick: () => publish(true) }, "Preview only"),
      open.length ? h("span", { class: "muted small" }, `${open.length} group(s) undecided${open.some((g) => g.mandatory) ? " — mandatory ones block the merge" : " — undecided semantic groups block; abstain explicitly to keep both"}`) : null)));

  view.append(h("div", { class: "grid two" },
    h("div", { class: "card" }, h("h2", {}, `Left · ${workspace}`), opList(frozen.leftOperations)),
    h("div", { class: "card" }, h("h2", {}, "Right · public"), opList(frozen.rightOperations))));

  async function publish(previewOnly) {
    try {
      workbench.result = await api.post(`/api/research/merge/${encodeURIComponent(workspace)}`, {
        radius: Number(radius),
        promote: [...workbench.promoted],
        decisions: workbench.choices,
        expectedLeftHead: frozen.heads.left,
        expectedRightHead: frozen.heads.right,
        previewOnly,
      });
      if (workbench.result.status === "APPLIED") { workbench.choices = {}; workbench.promoted = new Set(); }
    } catch (error) {
      workbench.result = { status: "ERROR", detail: error.message };
    }
    hooks.render();
  }
}

// ------------------------------------------------------------------ pipeline lab

export async function labView(view) {
  const catalog = await api.get("/api/research/cases");
  const params = { case: "ov4", method: "operation-guided", radius: "1", analyst: "flag", decider: "left", ...route.params };
  const go = (patch) => route.set("lab", { ...params, ...patch });

  view.append(pageHead("Pipeline lab",
    "Run the whole research pipeline on one built-in case in an isolated sandbox and inspect every intermediate artifact — from the frozen merge to the published transaction — next to the independent score."));
  view.append(h("div", { class: "banner warn" }, h("strong", {}, "Mock analyst, synthetic cases. "),
    "The built-in cases are self-authored analogues, not the published benchmark artifacts, and the analyst here is a mechanical stand-in. Use this page to understand and debug the pipeline, not to judge an LLM."));

  view.append(h("div", { class: "card toolbar" },
    field("Case", select(catalog.cases.map((c) => [c.id, `${c.id} — ${c.title}`]), params.case, (v) => go({ case: v }))),
    field("Method", select(catalog.methods, params.method, (v) => go({ method: v }))),
    field("Radius", select(["0", "1", "2", "3"], params.radius, (v) => go({ radius: v }))),
    field("Mock analyst", select([["flag", "flags every candidate"], ["none", "finds nothing"], ["insufficient", "insufficient context"]], params.analyst, (v) => go({ analyst: v }))),
    field("Mock decider", select([["left", "prefers LEFT"], ["right", "prefers RIGHT"], ["abstain", "abstains when allowed"]], params.decider, (v) => go({ decider: v }))),
    h("label", { class: "check" }, h("input", { type: "checkbox", checked: params.hints === "true", onchange: (e) => go({ hints: e.target.checked ? "true" : "" }) }), "show native hints to analyst")));

  const data = await api.get(`/api/research/lab?${new URLSearchParams(params)}`);
  const { trace, score, oracle } = data;
  const frozen = trace.frozen;

  view.append(h("div", { class: "card" },
    h("div", { class: "row" }, h("h2", { style: "margin:0" }, data.case.title), badge(data.case.family), badge(data.case.provenance, "warn"),
      h("span", { class: "muted small" }, METHOD_HELP[params.method])),
    h("p", { class: "muted", style: "margin:6px 0 0" }, data.case.description),
    data.case.requirements.map((r) => h("p", { class: "small", style: "margin:6px 0 0" }, h("strong", {}, "Requirement given to both sides: "), r))));

  view.append(h("div", { class: "tiles" },
    tile("Candidates", fmt.int(frozen.candidates.length), `${score.selectedEvidenceUnits}/${score.totalEvidenceUnits} evidence units · ${score.selectedElements}/${score.totalElements} elements`),
    tile("Candidate coverage", fmt.pct(score.coverage?.recall), `${score.coverage?.covered ?? 0} of ${score.coverage?.expected ?? 0} expected conflict(s)`),
    tile("Detection", `${score.detectionCombined?.tp ?? 0} TP · ${score.detectionCombined?.fp ?? 0} FP · ${score.detectionCombined?.fn ?? 0} FN`, "native + analyst, one-to-one matching"),
    tile("Model calls", fmt.int(score.callCount), `~${fmt.int(score.estimatedInputTokensTotal)} input tokens (estimate)`),
    tile("Outcome", score.status, score.converged === true ? "all workspaces converged" : score.converged === false ? "NOT converged" : "nothing published")));

  view.append(h("div", { class: "card" }, h("h2", {}, "1 · Frozen merge and interaction graph"),
    h("p", { class: "muted small" }, `Heads — base ${fmt.short(frozen.heads.base)}, left ${fmt.short(frozen.heads.left)}, right ${fmt.short(frozen.heads.right)}. `,
      frozen.nativeConflicts.length ? "Native conflicts: " : "No native syntactic conflict: these histories merge natively.",
      frozen.nativeConflicts.map((c) => [badge(`${c.nativeType} · ${c.need}`, c.need === "MANDATORY" ? "bad" : ""), " "])),
    interactionGraph(frozen)));

  view.append(h("div", { class: "card" }, h("h2", {}, "2 · Candidates, context tasks and analysis", h("span", { class: "count" }, frozen.candidates.length)),
    candidateCards(frozen)));

  view.append(h("div", { class: "card" }, h("h2", {}, "3 · Decision groups and plans", h("span", { class: "count" }, trace.groups.length)),
    groupCards(trace.groups, { empty: "No finding and no mandatory native conflict: nothing to decide." })));

  view.append(h("div", {}, h("h2", { style: "margin:18px 0 10px" }, "4 · Transaction"), transactionCard(trace.transaction, trace.apply)));

  // The oracle is shown to the researcher only. It was never available to selection, analyst or decider.
  view.append(h("div", { class: "card" },
    h("h2", {}, "5 · Independent oracle and score"),
    h("p", { class: "muted small" }, "Read by the scorer only, after everything above was finished."),
    oracle.conflicts.length === 0 ? h("div", { class: "muted" }, "The oracle expects no conflict in this case. Every finding is a false positive.") :
      h("div", { class: "table-wrap" }, h("table", {},
        h("thead", {}, h("tr", {}, h("th", {}, "Expected conflict"), h("th", {}, "Kind / type"), h("th", {}, "Evidence"), h("th", {}, "In a task?"), h("th", {}, "Decision"), h("th", {}, "Verification"))),
        h("tbody", {}, oracle.conflicts.map((c) => {
          const check = score.outcomeChecks.find((o) => o.conflictId === c.id) || {};
          const covered = score.coverage ? !score.coverage.missedIds.includes(c.id) : null;
          return h("tr", {},
            h("td", { class: "mono" }, c.id), h("td", {}, `${c.kind} / ${c.type}`),
            h("td", { class: "mono" }, `${c.left.join(", ")} × ${c.right.join(", ")} @ ${c.elements.join(", ")}`),
            h("td", {}, covered === null ? "–" : badge(covered ? "covered" : "missed", covered ? "good" : "bad")),
            h("td", {}, check.decision ?? "–"),
            h("td", {}, badge(check.verification ?? "–", statusKind(check.verification))));
        })))),
    h("div", { class: "row", style: "margin-top:10px" },
      score.preservationChecked !== null && score.preservationChecked !== undefined
        ? badge(`independent changes preserved: ${score.preservationHeld}/${score.preservationChecked}`, score.preservationHeld === score.preservationChecked ? "good" : "bad") : null,
      badge(`mandatory decisions accepted: ${score.mandatoryAccepted}/${score.mandatoryExpected}`, score.mandatoryAccepted === score.mandatoryExpected ? "good" : "bad"),
      score.semanticGroups ? badge(`semantic groups: ${score.semanticExecuted} executed, ${score.semanticAbstained} abstained`) : null),
    score.preservationFailures.length ? h("ul", { class: "small" }, score.preservationFailures.map((f) => h("li", {}, `lost: ${f}`))) : null));

  view.append(h("div", { class: "card" },
    h("h2", {}, "6 · Call ledger", h("span", { class: "count" }, trace.calls.length)),
    trace.calls.length === 0 ? h("div", { class: "empty" }, "No model call was needed.") :
      h("div", { class: "table-wrap" }, h("table", {},
        h("thead", {}, h("tr", {}, h("th", {}, "Call"), h("th", {}, "Purpose"), h("th", {}, "Subject"), h("th", { class: "num" }, "Est. input tokens"), h("th", { class: "num" }, "Reported in / out"), h("th", {}, "Attempt"), h("th", {}, "Result"))),
        h("tbody", {}, trace.calls.map((c) => h("tr", {},
          h("td", { class: "mono" }, c.callId), h("td", {}, c.purpose), h("td", { class: "mono" }, fmt.short(c.subjectId)),
          h("td", { class: "num" }, fmt.int(c.estimatedInputTokens)),
          h("td", { class: "num" }, c.inputTokens === null ? "not reported" : `${c.inputTokens} / ${c.outputTokens}`),
          h("td", {}, c.attempt), h("td", {}, c.error ? badge(c.error, "bad") : badge("ok", "good")))))))));

  view.append(h("div", { class: "grid two" },
    h("div", { class: "card" }, h("h2", {}, "Left operations"), opList(frozen.leftOperations)),
    h("div", { class: "card" }, h("h2", {}, "Right operations"), opList(frozen.rightOperations))));
}

// ------------------------------------------------------------------ benchmark

const benchmark = { key: null, data: null };

/** Horizontal bars, one series: value at the tip, thin marks, one hue. */
function barChart(title, subtitle, rows, format, keyLabel) {
  const max = Math.max(...rows.map((r) => r.value ?? 0), 1e-9);
  return h("div", { class: "card" },
    h("div", { class: "chart-title" }, title), h("div", { class: "chart-sub" }, subtitle),
    h("div", { class: "bars" }, rows.map((row) => [
      h("div", { class: `name ${row.label === keyLabel ? "key" : ""}` }, row.label),
      hover(h("div", { class: "track" },
        h("div", { class: `bar ${row.value ? "" : "zero"}`, style: `width:${row.value === null || row.value === undefined ? 0 : Math.max(0.5, (row.value / max) * 100)}%` })),
        `${row.label}\n${format(row.value)}${row.note ? "\n" + row.note : ""}`),
      h("div", { class: "val" }, format(row.value)),
    ])));
}

/** Stacked horizontal bars with a legend; segments separated by a 2px surface gap. */
function stackedChart(title, subtitle, rows, categories) {
  return h("div", { class: "card" },
    h("div", { class: "chart-title" }, title), h("div", { class: "chart-sub" }, subtitle),
    h("div", { class: "legend" }, categories.map((c, i) => h("span", {}, h("i", { class: "swatch square", style: `background:${seriesColor(i)}` }), c.label))),
    h("div", { class: "bars" }, rows.map((row) => {
      const total = categories.reduce((sum, c) => sum + (row.values[c.key] || 0), 0);
      return [
        h("div", { class: "name" }, row.label),
        h("div", { class: "track" }, h("div", { class: "stack" }, categories.map((c, i) => {
          const value = row.values[c.key] || 0;
          return value ? hover(h("div", { class: "seg", style: `flex:${value};background:${seriesColor(i)}` }), `${row.label}\n${c.label}: ${value} of ${total}`) : null;
        }))),
        h("div", { class: "val" }, total),
      ];
    })));
}

/** Line chart with two or more series, a legend, end labels and a crosshair tooltip. */
function lineChart(title, subtitle, labels, series, format) {
  const width = 640, height = 250, left = 58, right = 150, top = 14, bottom = 34;
  // Clean axis: round the top tick up to 1, 2, 2.5 or 5 × 10^n.
  const ticks = 4;
  const rawStep = Math.max(...series.flatMap((s) => s.values), 1) / ticks;
  const magnitude = 10 ** Math.floor(Math.log10(rawStep));
  const stepSize = [1, 2, 2.5, 5, 10].map((m) => m * magnitude).find((candidate) => candidate >= rawStep);
  const max = stepSize * ticks;
  const x = (i) => left + (labels.length === 1 ? 0 : (i / (labels.length - 1)) * (width - left - right));
  const y = (v) => top + (1 - v / max) * (height - top - bottom);
  const svg = h("svg", { class: "plot", viewBox: `0 0 ${width} ${height}`, role: "img", "aria-label": title });

  for (let i = 0; i <= ticks; i++) {
    const value = stepSize * i;
    svg.append(h("line", { class: "grid", x1: left, x2: width - right, y1: y(value), y2: y(value) }),
      h("text", { x: left - 8, y: y(value) + 4, "text-anchor": "end" }, format(value)));
  }
  labels.forEach((label, i) => svg.append(h("text", { x: x(i), y: height - 12, "text-anchor": "middle" }, label)));

  series.forEach((s, index) => {
    svg.append(h("polyline", { fill: "none", stroke: seriesColor(index), "stroke-width": 2, "stroke-linejoin": "round", "stroke-linecap": "round", points: s.values.map((v, i) => `${x(i)},${y(v)}`).join(" ") }));
    s.values.forEach((v, i) => svg.append(h("circle", { class: "ring", cx: x(i), cy: y(v), r: 4, fill: seriesColor(index) })));
    const last = s.values.length - 1;
    svg.append(h("text", { class: "strong", x: x(last) + 10, y: y(s.values[last]) + 4 }, `${s.label} · ${format(s.values[last])}`));
  });

  // Crosshair: one tooltip listing every series at the hovered x position.
  const cross = h("line", { class: "axis", y1: top, y2: height - bottom, x1: -10, x2: -10 });
  svg.append(cross);
  const overlay = h("rect", { x: left - 10, y: top, width: width - left - right + 20, height: height - top - bottom, fill: "transparent" });
  let index = 0;
  overlay.addEventListener("mousemove", (event) => {
    const box = svg.getBoundingClientRect();
    const px = ((event.clientX - box.left) / box.width) * width;
    index = Math.max(0, Math.min(labels.length - 1, Math.round(((px - left) / (width - left - right)) * (labels.length - 1))));
    cross.setAttribute("x1", x(index));
    cross.setAttribute("x2", x(index));
  });
  overlay.addEventListener("mouseleave", () => { cross.setAttribute("x1", -10); cross.setAttribute("x2", -10); });
  hover(overlay, () => `${labels[index]}\n` + series.map((s) => `${s.label}: ${format(s.values[index])}`).join("\n"));
  svg.append(overlay);

  return h("div", { class: "card" },
    h("div", { class: "chart-title" }, title), h("div", { class: "chart-sub" }, subtitle),
    h("div", { class: "legend" }, series.map((s, i) => h("span", {}, h("i", { class: "swatch", style: `background:${seriesColor(i)}` }), s.label))),
    svg);
}

export async function benchmarkView(view) {
  const params = { cases: "library", radius: "1", analyst: "flag", decider: "left", ...route.params };
  const go = (patch) => route.set("benchmark", { ...params, ...patch });
  // Only the experiment configuration identifies a result; table filters do not.
  const key = new URLSearchParams({ cases: params.cases, radius: params.radius, analyst: params.analyst, decider: params.decider }).toString();

  view.append(pageHead("Benchmark",
    "The offline experiment: every case × every arm on the real native engine, scored against independent oracles. Runs entirely with the mock provider — no model call is made."));
  view.append(h("div", { class: "card toolbar" },
    field("Cases", select([["library", "library (20 hand-written)"], ["isolated", "six isolated families"], ["generated", "generated noise matrix (30)"], ["all", "library + generated (50)"]], params.cases, (v) => go({ cases: v }))),
    field("Radius", select(["0", "1", "2"], params.radius, (v) => go({ radius: v }))),
    field("Mock analyst", select([["flag", "flags every candidate"], ["none", "finds nothing"]], params.analyst, (v) => go({ analyst: v }))),
    field("Mock decider", select([["left", "prefers LEFT"], ["right", "prefers RIGHT"], ["abstain", "abstains when allowed"]], params.decider, (v) => go({ decider: v }))),
    h("button", { onclick: async () => { benchmark.key = key; benchmark.data = null; hooks.render(); } }, benchmark.key === key && benchmark.data ? "Run again" : "Run benchmark")));

  if (benchmark.key !== key) {
    view.append(h("div", { class: "card" }, h("div", { class: "empty" }, "Choose a configuration and run the benchmark. It takes a few seconds.")));
    return;
  }
  if (!benchmark.data) {
    try {
      benchmark.data = await api.get(`/api/research/benchmark?${key}`);
    } catch (error) {
      view.append(errorBanner(error));
      return;
    }
  }

  const { summary, runs } = benchmark.data;
  const methods = summary.methods;
  const llmArms = methods.filter((m) => m.method !== "deterministic");
  const sum = (selector) => methods.reduce((total, m) => total + selector(m), 0);

  view.append(h("div", { class: "banner warn" }, h("strong", {}, `Provider: ${summary.providerMode}. `), summary.notice));
  view.append(h("div", { class: "tiles" },
    tile("Cases", fmt.int(summary.cases), "synthetic, self-authored"),
    tile("Runs", fmt.int(summary.runs), `${methods.length} arms`),
    tile("Merged", `${fmt.int(sum((m) => m.merged))} / ${fmt.int(summary.runs)}`, "published through the native transaction"),
    tile("Converged", `${fmt.int(sum((m) => m.converged))} / ${fmt.int(sum((m) => m.merged))}`, "equal logical hash on all workspaces"),
    tile("Model calls", fmt.int(sum((m) => m.calls)), "all mock")));

  view.append(h("div", { class: "grid two" },
    barChart("Candidate coverage by arm", "Share of expected conflicts whose evidence reached an analysis task. Misses stay in the denominator.",
      llmArms.map((m) => ({ label: m.method, value: m.candidateCoverage, note: `${m.coveredConflicts} of ${m.expectedConflicts} expected conflicts` })), fmt.pct, "operation-guided"),
    barChart("Estimated input tokens by arm", "Sum over all calls of all runs (estimate, ≈ 4 characters per token; a mock reports no usage).",
      llmArms.map((m) => ({ label: m.method, value: m.estimatedInputTokens, note: m.estimatedInputSavingsVsOperationsFull === null ? "" : `saving vs operations-full: ${fmt.pct(m.estimatedInputSavingsVsOperationsFull)}` })), fmt.int, "operation-guided")));

  const outcomeCategories = [
    { key: "VERIFIED_OK", label: "verified by constraint" }, { key: "UNVERIFIED", label: "executed, unverifiable" },
    { key: "UNRESOLVED", label: "abstained (unresolved)" }, { key: "NOT_DECIDED", label: "not detected / not decided" },
    { key: "VERIFIED_FAILED", label: "constraint violated" },
  ];
  const charts = [stackedChart("What happened to each expected conflict", "Per arm, every expected conflict of every case ends in exactly one of these outcomes.",
    methods.map((m) => ({ label: m.method, values: m.outcomeVerification })), outcomeCategories)];

  // Noise scaling: only meaningful for the generated matrix.
  const generated = runs.filter((r) => r.factors && r.factors.extraElements !== undefined);
  if (generated.length) {
    const level = (r) => `${r.factors.extraElements} el · ${2 * Number(r.factors.extraOperationsPerBranch)} ops`;
    const order = [...new Set(generated.slice().sort((a, b) => Number(a.factors.extraElements) - Number(b.factors.extraElements) || Number(a.factors.extraOperationsPerBranch) - Number(b.factors.extraOperationsPerBranch)).map(level))];
    const mean = (method, label) => {
      const set = generated.filter((r) => r.method === method && level(r) === label);
      return set.length ? set.reduce((t, r) => t + r.estimatedInputTokensTotal, 0) / set.length : 0;
    };
    charts.push(lineChart("Input tokens as unrelated model size and edits grow", "Mean estimated input tokens per scenario; x = unrelated elements · unrelated concurrent additions.",
      order, ["operation-guided", "operations-full"].map((method) => ({ label: method, values: order.map((label) => mean(method, label)) })), (v) => fmt.int(Math.round(v))));
  }
  view.append(h("div", { class: "grid two" }, charts));

  view.append(h("div", { class: "card" },
    h("h2", {}, "Arms"),
    h("div", { class: "table-wrap" }, h("table", { class: "compact" },
      h("thead", {}, h("tr", {},
        h("th", {}, "Arm"), h("th", { class: "num" }, "Runs"), h("th", { class: "num" }, "Merged"), h("th", { class: "num" }, "Coverage"),
        h("th", { class: "num" }, "Recall"), h("th", { class: "num" }, "Precision"), h("th", { class: "num" }, "FP on negatives"),
        h("th", { class: "num" }, "Mandatory ok"), h("th", { class: "num" }, "Semantic L/R"), h("th", { class: "num" }, "Abstained"),
        h("th", { class: "num" }, "Preserved"), h("th", { class: "num" }, "Calls"), h("th", { class: "num" }, "Est. tokens"), h("th", { class: "num" }, "Saving"))),
      h("tbody", {}, methods.map((m) => hover(h("tr", {},
        h("td", {}, m.method === "operation-guided" ? h("strong", {}, m.method) : m.method),
        h("td", { class: "num" }, m.runs), h("td", { class: "num" }, m.merged), h("td", { class: "num" }, fmt.pct(m.candidateCoverage)),
        h("td", { class: "num" }, fmt.pct(m.detectionCombined.recall)), h("td", { class: "num" }, fmt.pct(m.detectionCombined.precision)),
        h("td", { class: "num" }, m.falsePositivesOnNegatives), h("td", { class: "num" }, `${m.mandatoryAccepted}/${m.mandatoryExpected}`),
        h("td", { class: "num" }, `${m.semanticExecuted}/${m.semanticGroups}`), h("td", { class: "num" }, m.semanticAbstained),
        h("td", { class: "num" }, `${m.preservationHeld}/${m.preservationChecked}`), h("td", { class: "num" }, fmt.int(m.calls)),
        h("td", { class: "num" }, fmt.int(m.estimatedInputTokens)), h("td", { class: "num" }, fmt.pct(m.estimatedInputSavingsVsOperationsFull))), METHOD_HELP[m.method] || m.method)))))));

  const filters = { method: route.params.fm || "operation-guided", family: route.params.ff || "" };
  const families = [...new Set(runs.map((r) => r.family))].sort();
  const shown = runs.filter((r) => (!filters.method || r.method === filters.method) && (!filters.family || r.family === filters.family));
  const inLibrary = (id) => !id.startsWith("gen-");
  view.append(h("div", { class: "card" },
    h("div", { class: "row" }, h("h2", { style: "margin:0" }, "Runs", h("span", { class: "count" }, `${shown.length} of ${runs.length}`)), h("span", { class: "spacer" }),
      field("Arm", select([["", "all"], ...methods.map((m) => m.method)], filters.method, (v) => go({ fm: v, ff: filters.family }))),
      field("Family", select([["", "all"], ...families], filters.family, (v) => go({ fm: filters.method, ff: v })))),
    h("div", { class: "table-wrap", style: "max-height:460px;overflow-y:auto;margin-top:10px" }, h("table", {},
      h("thead", {}, h("tr", {},
        h("th", {}, "Case"), h("th", {}, "Family"), h("th", {}, "Arm"), h("th", {}, "Status"), h("th", { class: "num" }, "Candidates"),
        h("th", { class: "num" }, "Covered"), h("th", { class: "num" }, "TP/FP/FN"), h("th", {}, "Outcome"), h("th", { class: "num" }, "Elements sent"), h("th", { class: "num" }, "Est. tokens"))),
      h("tbody", {}, shown.map((r) => {
        const row = h("tr", { class: inLibrary(r.caseId) && r.method !== "deterministic" ? "clickable" : "" },
          h("td", { class: "mono" }, r.caseId), h("td", {}, r.family), h("td", {}, r.method), h("td", {}, badge(r.status, statusKind(r.status))),
          h("td", { class: "num" }, r.candidateCount), h("td", { class: "num" }, r.coverage ? `${r.coverage.covered}/${r.coverage.expected}` : "–"),
          h("td", { class: "num" }, r.detectionCombined ? `${r.detectionCombined.tp}/${r.detectionCombined.fp}/${r.detectionCombined.fn}` : "–"),
          h("td", {}, r.outcomeChecks.map((c) => badge(c.verification, statusKind(c.verification)))),
          h("td", { class: "num" }, r.totalElements ? `${r.selectedElements}/${r.totalElements}` : "–"), h("td", { class: "num" }, fmt.int(r.estimatedInputTokensTotal)));
        if (inLibrary(r.caseId) && r.method !== "deterministic") {
          row.addEventListener("click", () => route.set("lab", { case: r.caseId, method: r.method, radius: params.radius, analyst: params.analyst, decider: params.decider }));
        }
        return row;
      }))))));
}
