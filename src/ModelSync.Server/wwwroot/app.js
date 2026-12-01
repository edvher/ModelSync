// ModelSync frontend — entry module: the hash router and the collaboration
// views (overview, operation tree, models, conflict awareness).
// The research views live in research.js, shared helpers in ui.js.

import { h, api, fmt, badge, pageHead, field, select, hover, loading, errorBanner, route, hooks, seriesColor, tile } from "./ui.js";
import { mergeView, labView, benchmarkView } from "./research.js";
import { explorationView } from "./exploration.js";
import { editorView } from "./editor.js";
import { liveView } from "./live.js";

// ------------------------------------------------------------------ overview

async function overviewView(view) {
  const [overview, awareness] = await Promise.all([api.get("/api/overview"), api.get("/api/awareness")]);
  const realConflicts = awareness.pairs.reduce((sum, pair) => sum + pair.real, 0);
  const empty = overview.totalOperations === 0;

  const seed = async (scenario) => {
    await api.post(`/api/demo/seed?scenario=${scenario}`);
    render();
  };

  view.append(pageHead("Overview",
    "A central server keeps one operation tree: the public branch plus one branch per private workspace. Models are never stored — they are the replay of a branch.",
    h("button", { class: "secondary", onclick: render }, "Refresh")));

  if (empty) {
    view.append(h("div", { class: "banner" },
      h("strong", {}, "This server has no history yet. "),
      "Connect a client, ",
      h("button", { class: "link", onclick: () => route.set("editor", {}) }, "create workspaces and edit them in the editor"),
      ", or load a demo scenario: ",
      h("button", { class: "link", onclick: () => seed("car-window") }, "Car Power Window (two modellers, pending merge)"),
      " · ",
      h("button", { class: "link", onclick: () => seed("components") }, "small component model")));
  }

  view.append(h("div", { class: "tiles" },
    tile("Workspaces", fmt.int(overview.workspaces.length), "public + private branches"),
    tile("Operations", fmt.int(overview.totalOperations), `${fmt.int(overview.publicOperations)} on the public branch`),
    tile("Resolution operations", fmt.int(overview.resolutionOperations), "appended by merges, never rewritten"),
    tile("Brewing conflicts", fmt.int(realConflicts), "real conflicts between workspaces, before any merge")));

  const act = async (id, action) => {
    try {
      const result = await api.post(`/api/workspaces/${encodeURIComponent(id)}/${action}`);
      if (action === "commit" && !result.success) alert(result.reason);
      render();
    } catch (error) {
      alert(error.message);
    }
  };

  view.append(h("div", { class: "card" },
    h("h2", {}, "Workspaces"),
    h("div", { class: "table-wrap" }, h("table", {},
      h("thead", {}, h("tr", {},
        h("th", {}, "Workspace"), h("th", { class: "num" }, "Operations"), h("th", { class: "num" }, "Ahead"),
        h("th", { class: "num" }, "Behind"), h("th", { class: "num" }, "Elements"), h("th", {}, "State"), h("th", {}, ""))),
      h("tbody", {}, overview.workspaces.map((w) => h("tr", {},
        h("td", {}, h("span", { class: "mono" }, w.id), w.isPublic ? [" ", badge("public", "accent")] : null),
        h("td", { class: "num" }, fmt.int(w.operations)),
        h("td", { class: "num" }, w.isPublic ? "–" : fmt.int(w.ahead)),
        h("td", { class: "num" }, w.isPublic ? "–" : fmt.int(w.behind)),
        h("td", { class: "num" }, fmt.int(w.elements)),
        h("td", {}, w.isPublic ? "" : w.behind > 0 ? badge("needs merge", "warn") : w.ahead > 0 ? badge("can commit", "good") : badge("in sync")),
        h("td", {}, w.isPublic ? null : h("div", { class: "row" },
          w.behind > 0 ? h("button", { class: "secondary", onclick: () => route.set("merge", { workspace: w.id }) }, "Open merge workbench") : null,
          w.behind === 0 && w.ahead > 0 ? h("button", { class: "secondary", onclick: () => act(w.id, "commit") }, "Commit") : null,
          h("button", { class: "ghost", onclick: () => route.set("editor", { left: w.id }) }, "Edit"),
          h("button", { class: "ghost", onclick: () => route.set("models", { workspace: w.id }) }, "Model"))))))))));

  view.append(h("div", { class: "card" },
    h("h2", {}, "How a merge is analysed and resolved"),
    h("p", { class: "muted small" },
      "The research extension wraps the native engine. Everything except the two dashed steps is deterministic; the only step that can change a model is the native transaction at the end."),
    h("div", { class: "pipeline" },
      step("1 · Freeze", "pin base, left and right heads; native conflicts"),
      step("2 · Select", "operation footprints + structural neighbourhood → candidates"),
      step("3 · Context", "immutable, byte-stable task per candidate"),
      step("4 · Analyse", "model reports findings with evidence ids", "llm"),
      step("5 · Group & plan", "host builds LEFT / RIGHT plans"),
      step("6 · Decide", "model picks a plan id, or abstains (semantic only)", "llm"),
      step("7 · Gate", "pinned heads, known plan, feasibility"),
      step("8 · Publish", "native atomic transaction; history only grows", "native")),
    h("div", { class: "row", style: "margin-top:12px" },
      h("button", { onclick: () => route.set("lab", {}) }, "Open the pipeline lab"),
      h("button", { class: "secondary", onclick: () => route.set("benchmark", {}) }, "Run the offline benchmark"))));
}


function step(title, text, kind = "") {
  return h("div", { class: `step ${kind}` }, h("b", {}, title), h("span", {}, text));
}

// ------------------------------------------------------------------ operation tree

async function treeView(view) {
  const tree = await api.get("/api/tree");
  view.append(pageHead("Operation tree",
    "Every node is one operation. The public branch runs along the top lane; each private workspace has its own lane and is re-attached onto the public head when it merges.",
    h("button", { class: "secondary", onclick: render }, "Refresh")));

  const nodes = new Map(tree.nodes.map((n) => [n.id, n]));
  if (nodes.size <= 1) {
    view.append(h("div", { class: "card" }, h("div", { class: "empty" }, "The tree is empty. Edit a workspace in the editor, or load a demo scenario from the overview.")));
    return;
  }

  // Depth = distance from the root (x axis).
  const depth = new Map();
  const queue = [tree.root];
  depth.set(tree.root, 0);
  while (queue.length) {
    const id = queue.shift();
    for (const child of nodes.get(id).children) {
      depth.set(child, depth.get(id) + 1);
      queue.push(child);
    }
  }

  // Lanes: the public path first, then each workspace's own segment (y axis).
  const workspaces = Object.keys(tree.heads).sort((a, b) => (a === "P" ? -1 : b === "P" ? 1 : a.localeCompare(b)));
  const lane = new Map();
  workspaces.forEach((workspace, index) => {
    let current = tree.heads[workspace];
    while (current && !lane.has(current)) {
      lane.set(current, index);
      current = nodes.get(current).parent;
    }
  });
  for (const id of nodes.keys()) if (!lane.has(id)) lane.set(id, workspaces.length);

  // Only lanes that actually carry operations are drawn (a merged workspace sits on the public lane).
  const usedLanes = [...new Set(lane.values())].sort((a, b) => a - b);
  for (const [id, value] of lane) lane.set(id, usedLanes.indexOf(value));
  const laneNames = usedLanes.map((index) => (index < workspaces.length ? (workspaces[index] === "P" ? "public" : workspaces[index]) : "other"));

  // Colour follows the authoring workspace, in fixed sorted order.
  const authors = [...new Set(tree.nodes.filter((n) => n.type !== "Root").map((n) => n.workspace))].filter((w) => w).sort();
  const colorOf = (workspace) => seriesColor(authors.indexOf(workspace));

  // Long histories are compressed horizontally so the whole tree stays in view.
  const maxDepth = Math.max(...depth.values());
  const stepX = Math.max(9, Math.min(30, Math.floor(1040 / (maxDepth + 1))));
  const radius = stepX >= 20 ? 6 : stepX >= 13 ? 5 : 4;
  const stepY = 52, left = 96, top = 40;
  const x = (id) => left + depth.get(id) * stepX;
  const y = (id) => top + lane.get(id) * stepY;
  const width = left + (maxDepth + 2) * stepX + 60;
  const height = top + (laneNames.length - 1) * stepY + 26;

  const svg = h("svg", { class: "tree", width, height, viewBox: `0 0 ${width} ${height}` });
  laneNames.forEach((name, index) => {
    svg.append(h("text", { x: 8, y: top + index * stepY + 4, class: "strong" }, name));
    svg.append(h("line", { class: "grid", x1: left - 12, x2: width - 10, y1: top + index * stepY, y2: top + index * stepY }));
  });

  for (const node of nodes.values()) {
    if (!node.parent) continue;
    const [x1, y1, x2, y2] = [x(node.parent), y(node.parent), x(node.id), y(node.id)];
    const path = y1 === y2 ? `M${x1} ${y1} L${x2} ${y2}` : `M${x1} ${y1} C${x1 + 14} ${y1}, ${x2 - 14} ${y2}, ${x2} ${y2}`;
    svg.append(h("path", { class: "edge", d: path }));
  }

  const detail = h("div", { class: "muted small" }, "Hover or click a node to see its operation.");
  for (const node of nodes.values()) {
    const isRoot = node.type === "Root";
    // Resolution operations are diamonds, user operations circles: shape, not only colour, carries the distinction.
    const mark = node.isResolution
      ? h("rect", { class: "node", x: x(node.id) - radius, y: y(node.id) - radius, width: 2 * radius, height: 2 * radius, transform: `rotate(45 ${x(node.id)} ${y(node.id)})`, fill: colorOf(node.workspace) })
      : h("circle", { class: "node", cx: x(node.id), cy: y(node.id), r: isRoot ? 3 : radius, fill: isRoot ? "var(--text-2)" : colorOf(node.workspace) });
    hover(mark, `${isRoot ? "root" : node.label}\n${isRoot ? "" : `by ${node.workspace}${node.isResolution ? " · resolution" : ""}`}`);
    mark.addEventListener("click", () => {
      detail.replaceChildren(h("span", { class: "mono" }, node.label), ` · authored by ${node.workspace || "–"}`,
        node.isResolution ? [" ", badge("resolution", "warn")] : null, ` · id ${fmt.short(node.id)}`);
    });
    svg.append(mark);
    if (node.heads.length) {
      // The marker sits exactly above its node; the names go above the marker. (Centring
      // "▾ name" as one string put the marker half a label to the left of the node.)
      svg.append(h("text", { x: x(node.id), y: y(node.id) - radius - 3, "text-anchor": "middle", class: "strong" }, "▾"));
      // Near the right edge the names end at the node instead of being centred on it, so they are not cut off.
      const atEdge = x(node.id) > width - 120;
      svg.append(h("text", { x: atEdge ? x(node.id) + radius + 2 : x(node.id), y: y(node.id) - radius - 15, "text-anchor": atEdge ? "end" : "middle", class: "strong" },
        node.heads.map((w) => (w === "P" ? "public" : w)).join(", ")));
    }
  }

  view.append(h("div", { class: "card" },
    h("div", { class: "legend" },
      authors.map((workspace) => h("span", {}, h("i", { class: "swatch", style: `background:${colorOf(workspace)}` }), `authored by ${workspace}`)),
      h("span", {}, h("i", { class: "swatch square", style: "background:var(--text-2);transform:rotate(45deg)" }), "resolution operation"),
      h("span", {}, "▾ head of a workspace")),
    h("div", { class: "scroll-x" }, svg),
    detail));

  // Table view of the same data.
  const ordered = [...nodes.values()].filter((n) => n.type !== "Root").sort((a, b) => depth.get(a.id) - depth.get(b.id) || lane.get(a.id) - lane.get(b.id));
  view.append(h("div", { class: "card" },
    h("h2", {}, "Operations", h("span", { class: "count" }, ordered.length)),
    h("div", { class: "table-wrap", style: "max-height:360px;overflow-y:auto" }, h("table", {},
      h("thead", {}, h("tr", {}, h("th", { class: "num" }, "Depth"), h("th", {}, "Operation"), h("th", {}, "Author"), h("th", {}, "Kind"), h("th", {}, "Head of"))),
      h("tbody", {}, ordered.map((n) => h("tr", {},
        h("td", { class: "num" }, depth.get(n.id)), h("td", { class: "mono" }, n.label), h("td", {}, n.workspace),
        h("td", {}, n.isResolution ? badge("resolution", "warn") : "edit"), h("td", {}, n.heads.join(", ")))))))));
}

// ------------------------------------------------------------------ models

async function modelsView(view) {
  const workspaces = await api.get("/api/workspaces");
  const params = route.params;
  const current = params.workspace || workspaces.find((w) => w !== "P") || "P";
  const against = params.against || "P";
  const tombstones = params.tombstones === "1";
  const filter = (params.q || "").toLowerCase();
  const update = (patch) => route.set("models", { workspace: current, against, tombstones: tombstones ? "1" : "", q: params.q, ...patch });

  view.append(pageHead("Models",
    "A workspace's model is the replay of its branch. Compare any two workspaces element by element; deleted elements are tombstones and can be shown."));
  view.append(h("div", { class: "card toolbar" },
    field("Workspace", select(workspaces, current, (value) => update({ workspace: value }))),
    field("Compare with", select(workspaces, against, (value) => update({ against: value }))),
    field("Filter", h("input", { type: "search", value: params.q || "", placeholder: "id, type or value", onchange: (e) => update({ q: e.target.value }) })),
    h("label", { class: "check" }, h("input", { type: "checkbox", checked: tombstones, onchange: (e) => update({ tombstones: e.target.checked ? "1" : "" }) }), "show tombstones")));

  const [model, other] = await Promise.all([
    api.get(`/api/model/${encodeURIComponent(current)}?tombstones=${tombstones}`),
    api.get(`/api/model/${encodeURIComponent(against)}?tombstones=false`),
  ]);
  const otherById = new Map(other.elements.map((e) => [e.id, e]));
  const mineById = new Map(model.elements.map((e) => [e.id, e]));
  const text = (element) => Object.fromEntries(element.properties.map((p) => [p.name, p.text]));

  const cards = [];
  const counts = { added: 0, changed: 0, removed: 0 };
  for (const element of model.elements) {
    const reference = otherById.get(element.id);
    const mine = text(element);
    const theirs = reference ? text(reference) : {};
    let state = "";
    if (!element.alive) state = "tombstone";
    else if (!reference) state = "added";
    else if (JSON.stringify(mine) !== JSON.stringify(theirs) || element.type !== reference.type) state = "changed";
    if (counts[state] !== undefined) counts[state]++;
    cards.push({ element, state, mine, theirs });
  }
  for (const reference of other.elements) {
    if (!mineById.has(reference.id) || (mineById.get(reference.id).alive === false)) {
      if (!mineById.has(reference.id)) cards.push({ element: reference, state: "removed", mine: text(reference), theirs: text(reference) });
      counts.removed++;
    }
  }

  const visible = cards.filter(({ element, mine }) =>
    !filter || element.id.toLowerCase().includes(filter) || (element.type || "").toLowerCase().includes(filter) ||
    Object.values(mine).some((value) => String(value).toLowerCase().includes(filter)));

  view.append(h("div", { class: "tiles" },
    tile("Elements", fmt.int(model.elements.filter((e) => e.alive).length), `in ${current}`),
    tile("Added", fmt.int(counts.added), `not in ${against}`),
    tile("Changed", fmt.int(counts.changed), `differs from ${against}`),
    tile("Missing", fmt.int(counts.removed), `only in ${against}`)));

  if (!visible.length) {
    view.append(h("div", { class: "card" }, h("div", { class: "empty" }, "No elements to show.")));
    return;
  }

  view.append(h("div", { class: "elements" }, visible.map(({ element, state, mine, theirs }) =>
    h("div", { class: `element ${state === "tombstone" ? "removed" : state}` },
      h("div", { class: "head" },
        h("span", { class: "eid" }, element.id),
        h("span", { class: "row" },
          element.type ? badge(element.type) : null,
          state ? badge(state, state === "added" ? "good" : state === "changed" ? "warn" : "bad") : null)),
      h("dl", {}, Object.entries(mine).map(([name, value]) => [
        h("dt", {}, name),
        hover(h("dd", { class: state === "changed" && theirs[name] !== value ? "diff" : "" }, value),
          state === "changed" && theirs[name] !== value ? `in ${against}: ${theirs[name] ?? "(not set)"}` : value),
      ]))))));
}

// ------------------------------------------------------------------ awareness

async function awarenessView(view) {
  const data = await api.get("/api/awareness");
  view.append(pageHead("Conflict awareness",
    "Conflicts between every pair of workspaces, computed on their current heads — before anyone merges. Real conflicts will need a side choice; pseudo conflicts converge on their own.",
    h("button", { class: "secondary", onclick: render }, "Refresh")));

  if (data.workspaces.length < 2) {
    view.append(h("div", { class: "card" }, h("div", { class: "empty" }, "At least two workspaces are needed.")));
    return;
  }

  const pairOf = (a, b) => data.pairs.find((p) => (p.a === a && p.b === b) || (p.a === b && p.b === a));
  const max = Math.max(1, ...data.pairs.map((p) => p.real));
  const detail = h("div", {});
  const show = (pair) => {
    detail.replaceChildren(h("div", { class: "card" },
      h("h2", {}, `${pair.a} ↔ ${pair.b}`, h("span", { class: "count" }, `${pair.real} real · ${pair.pseudo} pseudo`)),
      pair.conflicts.length === 0 ? h("div", { class: "empty" }, "No conflicts between these two workspaces.") :
        h("div", { class: "table-wrap" }, h("table", {},
          h("thead", {}, h("tr", {}, h("th", {}, "Severity"), h("th", {}, "Type"), h("th", {}, "Category"), h("th", {}, "Policy"), h("th", {}, pair.a), h("th", {}, pair.b))),
          h("tbody", {}, pair.conflicts.map((c) => h("tr", {},
            h("td", {}, badge(c.severity, c.severity === "Real" ? "bad" : "")), h("td", {}, c.mergeType), h("td", {}, c.category), h("td", {}, c.policy),
            h("td", { class: "mono" }, c.parent), h("td", { class: "mono" }, c.child))))))));
  };

  // Heat cells: one sequential hue (light → dark = few → many); the number is always printed.
  const cell = (a, b) => {
    if (a === b) return h("td", { class: "muted", style: "text-align:center" }, "·");
    const pair = pairOf(a, b);
    const strength = pair.real / max;
    const background = pair.real === 0 ? "transparent" : `color-mix(in oklab, var(--series-1) ${Math.round(18 + strength * 60)}%, var(--surface))`;
    const td = h("td", { class: "heat", style: `background:${background}`, onclick: () => show(pair) },
      h("strong", {}, pair.real), pair.pseudo ? h("span", { class: "muted small" }, ` +${pair.pseudo}`) : null);
    return hover(td, `${a} ↔ ${b}\n${pair.real} real, ${pair.pseudo} pseudo conflict(s)\nclick for details`);
  };

  view.append(h("div", { class: "card" },
    h("h2", {}, "Pairwise matrix"),
    h("p", { class: "muted small" }, "Cell: real conflicts (+ pseudo). Click a cell for the conflicting operations."),
    h("div", { class: "table-wrap" }, h("table", {},
      h("thead", {}, h("tr", {}, h("th", {}, ""), data.workspaces.map((w) => h("th", { style: "text-align:center" }, w)))),
      h("tbody", {}, data.workspaces.map((a) => h("tr", {}, h("th", {}, a), data.workspaces.map((b) => cell(a, b)))))))));
  view.append(detail);
  const first = [...data.pairs].sort((p, q) => q.real - p.real)[0];
  if (first) show(first);
}

// ------------------------------------------------------------------ router

const routes = {
  overview: overviewView,
  editor: editorView,
  tree: treeView,
  models: modelsView,
  awareness: awarenessView,
  merge: mergeView,
  lab: labView,
  benchmark: benchmarkView,
  live: liveView,
  exploration: explorationView,
};

let renderToken = 0;
async function render() {
  const name = (location.hash.replace(/^#\//, "").split("?")[0]) || "overview";
  const handler = routes[name] || overviewView;
  document.querySelectorAll("#nav a").forEach((a) => a.classList.toggle("active", a.dataset.route === name));
  const view = document.getElementById("view");
  const token = ++renderToken;
  const next = h("div", {});
  view.replaceChildren(loading());
  try {
    await handler(next);
  } catch (error) {
    next.append(errorBanner(error));
  }
  if (token === renderToken) view.replaceChildren(next); // ignore results of a superseded navigation
}

hooks.render = render;
window.addEventListener("hashchange", render);

document.getElementById("theme-toggle").addEventListener("click", () => {
  const root = document.documentElement;
  const dark = root.dataset.theme ? root.dataset.theme === "dark" : matchMedia("(prefers-color-scheme: dark)").matches;
  root.dataset.theme = dark ? "light" : "dark";
});

api.get("/api/overview")
  .then((o) => { document.getElementById("server-state").textContent = `${o.workspaces.length} workspaces`; })
  .catch(() => { document.getElementById("server-state").textContent = "offline"; });

render();
