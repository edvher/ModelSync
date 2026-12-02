// ModelSync frontend — the workspace editor.
//
// Two workspaces side by side. Every edit made here is one native operation
// sent to POST /api/workspaces/{id}/operations — the same operations an SDK
// client sends — so models and metamodels can be changed, conflicts produced
// and merges tried out without writing a client. Workspaces are created,
// reset and removed here as well; update and commit are the native ones.
//
// The page keeps its own state and redraws in place after every action
// (no route change), so the scroll position and the two panes stay put.

import { h, api, fmt, badge, pageHead, field, select, hover, errorBanner, route } from "./ui.js";

const PUBLIC = "P";
const label = (workspace) => (workspace === PUBLIC ? "public" : workspace);
const enc = encodeURIComponent;

const VALUE_KINDS = [["text", "text"], ["number", "number"], ["boolean", "true / false"], ["reference", "→ element"]];

/** Turns what was typed into a typed value; the server validates it again. */
function typedValue(kind, text) {
  if (kind === "number") return { kind: /^\s*-?\d+\s*$/.test(text) ? "Integer" : "Double", content: text.trim() };
  if (kind === "boolean") return { kind: "Boolean", content: text.trim().toLowerCase() };
  if (kind === "reference") return { kind: "Reference", content: text.trim() };
  return { kind: "String", content: text };
}

const valueText = (value) => (value.kind === "Reference" ? `→ ${value.content}` : value.content);

/** A comparable rendering of a property, used to mark what differs from the other pane. */
function propertyText(property) {
  if (property.kind === "single") return valueText(property.value);
  if (property.kind === "set") return `{${property.values.map(valueText).join(", ")}}`;
  if (property.kind === "map") return `{${property.entries.map((e) => `${e.key}: ${valueText(e.value)}`).join(", ")}}`;
  return `[${property.items.filter((i) => !i.deleted).map((i) => valueText(i.value)).join(", ")}]`;
}

export async function editorView(view) {
  const params = route.params;
  const state = {
    left: params.left || null,
    right: params.right || null,
    showDeleted: params.deleted === "1",
    filter: "",
    notice: { top: null, left: null, right: null }, // { kind, title, lines }
    open: new Set(), // "side|element" whose add-property form is open
    draft: { left: {}, right: {} }, // prefilled new-element form
    refocus: null, // data-key of the control to focus after a redraw
    highlight: null, // element id to mark in both panes
    recipesOpen: params.recipes === "1",
    all: [], // every workspace id, for the pane selects
  };

  const recipes = await api.get("/api/editor-recipes");
  const root = h("div", {});
  view.append(root);

  const remember = () => {
    const query = new URLSearchParams();
    if (state.left) query.set("left", state.left);
    if (state.right) query.set("right", state.right);
    if (state.showDeleted) query.set("deleted", "1");
    if (state.recipesOpen) query.set("recipes", "1");
    window.history.replaceState(null, "", `#/editor${query.toString() ? "?" + query : ""}`);
  };

  /** Runs an action, reports its failure where it happened, and redraws either way. */
  const act = async (where, action) => {
    try {
      // Messages and the highlight belong to the action before this one.
      state.notice = { top: null, left: null, right: null };
      state.highlight = null;
      await action();
    } catch (error) {
      state.notice[where] = { kind: "bad", title: "Not applied. ", lines: [error.message] };
    }
    await draw();
  };

  const apply = (workspace, side, ...operations) =>
    act(side, () => api.post(`/api/workspaces/${enc(workspace)}/operations`, { operations }));

  // ---------------------------------------------------------------- drawing

  async function draw() {
    try {
      await redraw();
    } catch (error) {
      root.replaceChildren(errorBanner(error));
    }
  }

  /** Shows a workspace in one pane; if the other pane shows it already, the two swap. */
  function show(side, id) {
    const other = side === "left" ? "right" : "left";
    if (state[other] === id) state[other] = state[side];
    state[side] = id;
    draw();
  }

  async function redraw() {
    const overview = await api.get("/api/overview");
    const all = overview.workspaces.map((w) => w.id);
    state.all = all;
    const privates = all.filter((w) => w !== PUBLIC);
    if (!all.includes(state.left)) state.left = privates[0] || null;
    if (!all.includes(state.right) || state.right === state.left) state.right = privates.find((w) => w !== state.left) || (state.left ? PUBLIC : null);
    remember();

    const [left, right] = await Promise.all([state.left, state.right].map((w) => (w ? api.get(`/api/editor/${enc(w)}`) : null)));
    const between = left && right && !left.isPublic && !right.isPublic
      ? await api.get(`/api/conflicts?a=${enc(left.workspace)}&b=${enc(right.workspace)}`) : null;

    const scroll = window.scrollY;
    document.getElementById("tooltip").hidden = true; // a tooltip whose element is about to be replaced would stay
    // replaceChildren() would print a null as text, so absent parts are filtered out.
    root.replaceChildren(...[
      pageHead("Workspace editor",
        "Edit two workspaces side by side. Every change is one operation on that workspace's branch — the model and its metamodel alike, because types are ordinary elements. Edit the same thing on both sides to make a conflict, then commit one side and update the other to merge it.",
        h("button", { class: "secondary", onclick: () => draw() }, "Refresh")),
      noticeBanner("top"),
      workspacesCard(overview, privates),
      privates.length ? recipesCard(left, right) : null,
      between ? betweenCard(left, right, between) : null,
      left ? h("div", { class: "ed-panes" }, pane("left", left, right), right ? pane("right", right, left) : null) : null,
    ].filter(Boolean));
    window.scrollTo(0, scroll);

    if (state.refocus) {
      const target = root.querySelector(`[data-key="${CSS.escape(state.refocus)}"]`);
      if (target) {
        target.focus();
        if (target.setSelectionRange && typeof target.value === "string") target.setSelectionRange(target.value.length, target.value.length);
      }
      state.refocus = null;
    }
    if (state.highlight) {
      const target = root.querySelector(".ed-element.hl");
      if (target && (target.getBoundingClientRect().top < 0 || target.getBoundingClientRect().bottom > window.innerHeight)) {
        target.scrollIntoView({ block: "center" });
      }
    }
  }

  function noticeBanner(where) {
    const notice = state.notice[where];
    if (!notice) return null;
    return h("div", { class: `banner ${notice.kind} ed-notice` },
      h("div", {}, h("strong", {}, notice.title), notice.lines.length === 1 ? notice.lines[0] : null,
        notice.lines.length > 1 ? h("ul", { class: "ed-lines" }, notice.lines.map((line) => h("li", {}, line))) : null),
      h("button", { class: "ghost", title: "Dismiss", onclick: () => { state.notice[where] = null; draw(); } }, "×"));
  }

  // ---------------------------------------------------------------- workspaces

  function workspacesCard(overview, privates) {
    const name = h("input", { type: "text", placeholder: "new workspace, e.g. carol", "data-key": "new-workspace", size: 22 });
    const create = (id) => act("top", async () => {
      await api.post("/api/workspaces", { id });
      if (!state.left || state.left === PUBLIC) state.left = id;
      else if (!state.right || state.right === PUBLIC) state.right = id;
    });
    name.addEventListener("keydown", (event) => { if (event.key === "Enter" && name.value.trim()) create(name.value.trim()); });

    const remove = (w) => {
      const warning = w.ahead > 0 ? `\n\nIts ${w.ahead} unpublished operation(s) will be discarded. What it committed stays in the public history.` : "";
      if (!confirm(`Delete workspace "${w.id}"?${warning}`)) return;
      act("top", () => api.del(`/api/workspaces/${enc(w.id)}`));
    };
    const reset = (w) => {
      if (!confirm(`Discard the ${w.ahead} unpublished operation(s) of "${w.id}"?\n\nThe workspace starts again at the public head.`)) return;
      act("top", () => api.post(`/api/workspaces/${enc(w.id)}/reset`));
    };
    return h("div", { class: "card" },
      h("div", { class: "ed-cardhead" },
        h("h2", {}, "Workspaces", h("span", { class: "count" }, `${privates.length} private + public`)),
        h("div", { class: "row" }, name,
          h("button", { onclick: () => name.value.trim() && create(name.value.trim()) }, "Create workspace"))),
      privates.length === 0
        ? h("div", { class: "banner" },
            h("strong", {}, "No private workspace yet. "),
            "A workspace is a branch that starts at the public head. Create two to edit concurrently: ",
            h("button", { class: "link", onclick: () => act("top", async () => {
              await api.post("/api/workspaces", { id: "alice" });
              await api.post("/api/workspaces", { id: "bob" });
            }) }, "create alice and bob"),
            overview.totalOperations === 0 ? [" · or ", h("button", { class: "link", onclick: () => act("top", () => api.post("/api/demo/seed?scenario=car-window")) }, "load the demo model")] : null)
        : h("div", { class: "table-wrap" }, h("table", { class: "ed-workspaces" },
            h("thead", {}, h("tr", {}, h("th", {}, "Workspace"), h("th", {}, "State"), h("th", { class: "num" }, "Unpublished"),
              h("th", { class: "num" }, "Incoming"), h("th", { class: "num" }, "Elements"), h("th", {}, "Show in"), h("th", {}, ""))),
            h("tbody", {}, overview.workspaces.map((w) => h("tr", {},
              h("td", {}, h("span", { class: "mono" }, w.id), w.isPublic ? [" ", badge("public", "accent")] : null),
              h("td", {}, w.isPublic ? h("span", { class: "muted small" }, "changes only through commits")
                : w.behind > 0 ? badge("needs update", "warn") : w.ahead > 0 ? badge("can commit", "good") : badge("in sync")),
              h("td", { class: "num" }, w.isPublic ? "–" : fmt.int(w.ahead)),
              h("td", { class: "num" }, w.isPublic ? "–" : fmt.int(w.behind)),
              h("td", { class: "num" }, fmt.int(w.elements)),
              h("td", {}, h("div", { class: "row tight" },
                h("button", { class: state.left === w.id ? "ed-on" : "ghost", onclick: () => show("left", w.id) }, "left"),
                h("button", { class: state.right === w.id ? "ed-on" : "ghost", onclick: () => show("right", w.id) }, "right"))),
              h("td", {}, w.isPublic ? null : h("div", { class: "row tight" },
                w.ahead > 0 ? h("button", { class: "ghost", onclick: () => reset(w) }, "Discard changes") : null,
                h("button", { class: "ghost danger", onclick: () => remove(w) }, "Delete")))))))));
  }

  // ---------------------------------------------------------------- recipes

  function recipesCard(left, right) {
    const ready = left && right && !left.isPublic && !right.isPublic;
    const run = (recipe) => act("top", async () => {
      const result = await api.post(`/api/editor-recipes/${recipe.id}?left=${enc(left.workspace)}&right=${enc(right.workspace)}`);
      state.highlight = result.element;
      state.filter = "";
      // The answer lists every conflict between the two workspaces; only this recipe's are named here.
      const own = result.conflicts.filter((c) => c.element === result.element || c.element.startsWith(`${result.element}-`));
      const found = own.length
        ? `For this element the detector reports: ${own.map((c) => `${c.severity.toLowerCase()} ${c.mergeType} ${c.category}`).join(", ")}.`
        : "For this element the detector reports no conflict.";
      state.notice.top = {
        kind: "good",
        title: `“${recipe.title}” prepared on element ${result.element}. `,
        lines: [...result.steps, found,
          `Now merge it yourself: commit ${result.right}, then update ${result.left} — or the other way round.`],
      };
    });

    const groups = [...new Set(recipes.map((r) => r.group))];
    const details = h("details", { class: "ed-recipes", open: state.recipesOpen, ontoggle: (event) => { state.recipesOpen = event.target.open; remember(); } },
      h("summary", {}, "Create a conflict with one click"),
      h("p", { class: "muted small" },
        ready
          ? `A recipe publishes a fresh element, lets ${left.workspace} and ${right.workspace} pull it, and applies one edit on each side through the normal workspace API. It merges nothing — that part is yours.`
          : "Show two private workspaces in the panes to run a recipe."),
      groups.map((group) => [
        h("h3", {}, group),
        h("div", { class: "ed-recipe-grid" }, recipes.filter((r) => r.group === group).map((recipe) =>
          hover(h("button", { class: "ed-recipe secondary", disabled: !ready, onclick: () => run(recipe) },
            h("span", { class: "ed-recipe-title" }, recipe.title),
            h("span", { class: "ed-recipe-sides" },
              h("span", {}, h("b", {}, ready ? left.workspace : "left"), ` ${recipe.leftDoes}`),
              h("span", {}, h("b", {}, ready ? right.workspace : "right"), ` ${recipe.rightDoes}`)),
            recipe.expectedCategory
              ? badge(`${recipe.expectedSeverity === "Real" ? "real" : "pseudo"} · ${recipe.expectedCategory}`, recipe.expectedSeverity === "Real" ? "bad" : "")
              : badge("no native conflict", "good")), recipe.note))),
      ]));
    return h("div", { class: "card" }, details);
  }

  // ---------------------------------------------------------------- between the panes

  function conflictTable(conflicts, a, b) {
    return h("div", { class: "table-wrap" }, h("table", { class: "compact ed-conflicts" },
      h("thead", {}, h("tr", {}, h("th", {}, "Conflict"), h("th", {}, a), h("th", {}, b), h("th", {}, "Resolution"))),
      h("tbody", {}, conflicts.map((c) => h("tr", {},
        h("td", {}, badge(c.severity === "Real" ? "real" : "pseudo", c.severity === "Real" ? "bad" : ""), ` ${c.mergeType} · ${c.category}`),
        h("td", { class: "mono" }, c.aOperation || c.parent), h("td", { class: "mono" }, c.bOperation || c.child),
        h("td", {}, c.requiresResolution ? (c.policy === "Choose" ? "needs a winner" : "resolved by rule") : "none needed"))))));
  }

  /** The same conflicts for the narrow pane: one block per conflict, both operations on their own line. */
  function conflictList(conflicts, a, b) {
    const resolution = (c) => (c.requiresResolution ? (c.policy === "Choose" ? "needs a winner" : "resolved by rule") : "no resolution needed");
    return h("div", { class: "ed-clist" }, conflicts.map((c) => h("div", { class: "ed-citem" },
      h("div", {}, badge(c.severity === "Real" ? "real" : "pseudo", c.severity === "Real" ? "bad" : ""), ` ${c.mergeType} · ${c.category} `,
        h("span", { class: "muted small" }, `— ${resolution(c)}`)),
      h("div", { class: "ed-cop" }, h("b", {}, a), h("span", { class: "mono" }, c.aOperation)),
      h("div", { class: "ed-cop" }, h("b", {}, b), h("span", { class: "mono" }, c.bOperation)))));
  }

  function betweenCard(left, right, conflicts) {
    const real = conflicts.filter((c) => c.severity === "Real").length;
    return h("div", { class: "card" },
      h("h2", {}, `${left.workspace} ↔ ${right.workspace}`,
        h("span", { class: "count" }, conflicts.length ? `${real} real · ${conflicts.length - real} pseudo conflict(s) on their current heads` : "no conflict on their current heads")),
      conflicts.length
        ? [h("p", { class: "muted small" }, "What the detector sees between the two workspaces before anyone merges. The conflict is met when one of them has committed and the other updates."),
           conflictTable(conflicts, left.workspace, right.workspace)]
        : h("div", { class: "empty" }, "Change the same property, list position or element on both sides — or use a recipe above — and the conflict shows up here."));
  }

  // ---------------------------------------------------------------- one pane

  function pane(side, data, other) {
    const workspace = data.workspace;
    const readOnly = data.isPublic;
    const needWinner = data.pendingConflicts.filter((c) => c.requiresResolution && c.policy === "Choose").length;

    const update = (strategy) => act(side, async () => {
      const result = await api.post(`/api/workspaces/${enc(workspace)}/update?strategy=${strategy}`);
      state.notice[side] = {
        kind: "good",
        title: result.upToDate ? "Already up to date. " : `Updated: pulled ${result.pulled} operation(s), met ${result.conflicts} conflict(s)${result.conflicts ? ` — ${strategy === "ParentWins" ? "public" : workspace} wins` : ""}. `,
        lines: [
          ...result.conflictDetails.map((c) => `${c.severity} ${c.mergeType} ${c.category}: ${c.aOperation}  ×  ${c.bOperation}`),
          ...result.resolutions.map((text) => `resolution appended: ${text}`),
        ],
      };
    });
    const commit = () => act(side, async () => {
      const result = await api.post(`/api/workspaces/${enc(workspace)}/commit`);
      state.notice[side] = result.success
        ? { kind: "good", title: `Committed ${result.committed} operation(s) to the public branch. `, lines: [] }
        : { kind: "warn", title: "Not committed. ", lines: [result.reason] };
    });

    const actions = [];
    if (!readOnly) {
      if (data.behind > 0 && needWinner > 0) {
        actions.push(
          h("button", { onclick: () => update("ChildWins") }, `Update · ${workspace} wins`),
          h("button", { class: "secondary", onclick: () => update("ParentWins") }, "Update · public wins"),
          h("button", { class: "link", onclick: () => route.set("merge", { workspace }) }, "decide one by one"));
      } else if (data.behind > 0) {
        actions.push(h("button", { onclick: () => update("ChildWins") }, `Update · pull ${data.behind}`));
      } else if (data.ahead > 0) {
        actions.push(h("button", { onclick: commit }, `Commit ${data.ahead} operation(s)`));
      }
    }

    const status = readOnly
      ? [badge("read-only"), h("span", { class: "muted small" }, "the public model changes only through commits")]
      : [data.ahead ? badge(`${data.ahead} unpublished`, "good") : null,
         data.behind ? badge(`${data.behind} incoming`, "warn") : null,
         data.pendingConflicts.length ? badge(`${data.pendingConflicts.length} conflict(s) on update`, needWinner ? "bad" : "") : null,
         !data.ahead && !data.behind ? badge("in sync with public") : null];

    const others = new Map((other ? other.elements : []).map((e) => [e.id, e]));
    const alive = data.elements.filter((e) => e.alive);
    const query = state.filter.toLowerCase();
    const matches = (e) => !query || e.id.toLowerCase().includes(query) || (e.name || "").toLowerCase().includes(query) ||
      (e.type || "").toLowerCase().includes(query) || e.properties.some((p) => p.name.toLowerCase().includes(query) || propertyText(p).toLowerCase().includes(query));

    // Groups: elements used as a type first (the metamodel), then instances per type, then the rest.
    const groups = [];
    const types = alive.filter((e) => e.instances > 0 && matches(e));
    if (types.length) groups.push(["Types — elements used as the type of others (metamodel)", types]);
    const typeIds = [...new Set(alive.filter((e) => e.type && e.instances === 0).map((e) => e.type))].sort();
    for (const type of typeIds) {
      const members = alive.filter((e) => e.type === type && e.instances === 0 && matches(e));
      const typeElement = alive.find((e) => e.id === type);
      if (members.length) groups.push([`Instances of ${typeElement && typeElement.name ? `${typeElement.name} (${type})` : type}`, members]);
    }
    const untyped = alive.filter((e) => !e.type && e.instances === 0 && matches(e));
    if (untyped.length) groups.push(["Elements without a type", untyped]);
    const deleted = data.elements.filter((e) => !e.alive && matches(e));
    if (state.showDeleted && deleted.length) groups.push(["Deleted elements (tombstones)", deleted]);

    const search = h("input", { type: "search", placeholder: "filter elements", value: state.filter, "data-key": `${side}|filter` });
    search.addEventListener("input", () => { state.filter = search.value; state.refocus = `${side}|filter`; draw(); });

    return h("div", { class: "card ed-pane" },
      h("div", { class: "ed-panehead" },
        field(side === "left" ? "Left workspace" : "Right workspace",
          select(state.all.map((w) => [w, label(w)]), workspace, (value) => show(side, value))),
        h("div", { class: "row tight ed-status" }, status),
        h("div", { class: "spacer" }),
        h("div", { class: "row tight" }, actions)),
      noticeBanner(side),
      !readOnly && data.behind > 0 && data.pendingConflicts.length
        ? h("div", { class: "ed-pending" },
            h("div", { class: "small" }, h("strong", {}, "Updating will meet: "),
              needWinner ? `${needWinner} conflict(s) need a winner — choose a side above, or decide one by one in the merge workbench.` : "nothing that needs a choice; the update resolves it by rule."),
            conflictList(data.pendingConflicts, "public", workspace))
        : null,
      h("div", { class: "ed-toolbar" }, search,
        h("label", { class: "check" }, h("input", { type: "checkbox", checked: state.showDeleted,
          onchange: (event) => { state.showDeleted = event.target.checked; draw(); } }), `show deleted (${data.elements.length - alive.length})`)),
      readOnly ? null : newElementForm(side, data),
      groups.length === 0
        ? h("div", { class: "empty" }, alive.length === 0
            ? (readOnly ? "The public model is empty. Commit a workspace to publish something."
              : "This model is empty. Add an element above — an element can serve as the type of other elements; that is how a metamodel is built.")
            : "No element matches the filter.")
        : groups.map(([title, members]) => [
            h("div", { class: "ed-group" }, title, h("span", { class: "count" }, ` ${members.length}`)),
            members.map((element) => elementCard(side, data, element, others.get(element.id), other, readOnly)),
          ]),
      operationLog("Unpublished operations of this workspace", data.unpublished, "Nothing unpublished."),
      readOnly ? null : operationLog("Incoming from the public branch", data.incoming, "Nothing to pull."));
  }

  function operationLog(title, operations, empty) {
    return h("details", { class: "ed-history" },
      h("summary", {}, `${title} (${operations.length})`),
      operations.length === 0 ? h("div", { class: "muted small" }, empty)
        : h("ul", { class: "oplist" }, operations.map((op) => h("li", {},
            h("span", { class: "opid" }, op.id), h("span", {}, op.text),
            op.isResolution ? badge("resolution", "warn") : null,
            h("span", { class: "muted" }, `· ${op.author}`)))));
  }

  // ---------------------------------------------------------------- elements

  function newElementForm(side, data) {
    const workspace = data.workspace;
    const draft = state.draft[side];
    const listId = `ed-types-${side}`;
    const name = h("input", { type: "text", placeholder: "name", value: draft.name || "", "data-key": `${side}|new-name` });
    const id = h("input", { type: "text", placeholder: "id (optional)", value: draft.id || "", size: 14 });
    const type = h("input", { type: "text", placeholder: "type (optional)", value: draft.type || "", list: listId, size: 16 });
    const taken = new Set(data.elements.map((e) => e.id));

    const submit = () => {
      const given = id.value.trim();
      let elementId = given || name.value.trim().toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "") || "element";
      if (!given) {
        const base = elementId;
        for (let n = 2; taken.has(elementId); n++) elementId = `${base}-${n}`;
      }
      const operations = [{ type: "CreateElement", element: elementId, elementType: type.value.trim() || null }];
      if (name.value.trim()) operations.push({ type: "SetProperty", element: elementId, property: "name", value: { kind: "String", content: name.value.trim() } });
      state.draft[side] = { type: type.value.trim() }; // keep the type: several instances in a row
      state.refocus = `${side}|new-name`;
      act(side, async () => {
        await api.post(`/api/workspaces/${enc(workspace)}/operations`, { operations });
        state.highlight = elementId;
      });
    };
    for (const input of [name, id, type]) input.addEventListener("keydown", (event) => { if (event.key === "Enter") submit(); });

    return h("div", { class: "ed-new" },
      h("span", { class: "ed-new-label" }, "New element"), name, id, type,
      h("datalist", { id: listId }, data.elements.filter((e) => e.alive).map((e) => h("option", { value: e.id }, e.name || e.id))),
      h("button", { onclick: submit }, "Add"));
  }

  function elementCard(side, data, element, twin, other, readOnly) {
    const workspace = data.workspace;
    const editable = !readOnly && element.alive;
    const otherName = other ? label(other.workspace) : "";
    const twinProperties = new Map((twin ? twin.properties : []).map((p) => [p.name, p]));
    const marks = [];
    if (other && !twin) marks.push(badge(`not in ${otherName}`, "good"));
    else if (other && twin && twin.alive !== element.alive) marks.push(badge(element.alive ? `deleted in ${otherName}` : `alive in ${otherName}`, "warn"));

    const head = h("div", { class: "ed-ehead" },
      h("div", {},
        h("span", { class: "ed-ename" }, element.name || element.id),
        element.name ? h("span", { class: "mono muted" }, ` ${element.id}`) : null),
      h("div", { class: "row tight" },
        element.type ? hover(badge(`: ${element.type}`, "accent"), `type: element ${element.type}`) : null,
        element.instances ? badge(`type of ${element.instances}`) : null,
        !element.alive ? badge("deleted", "bad") : null,
        marks,
        editable ? h("button", { class: "ghost", title: "Create an element whose type is this element",
          onclick: () => { state.draft[side] = { type: element.id }; state.refocus = `${side}|new-name`; draw(); } }, "+ instance") : null,
        editable ? h("button", { class: "ghost danger", title: "Delete (soft: the element becomes a tombstone)",
          onclick: () => apply(workspace, side, { type: "DeleteElement", element: element.id }) }, "Delete") : null,
        !readOnly && !element.alive ? h("button", { class: "ghost", title: "A create with the same id resurrects the element with its retained properties",
          onclick: () => apply(workspace, side, { type: "CreateElement", element: element.id, elementType: element.type }) }, "Re-create") : null));

    const rows = element.properties.map((property) => {
      const theirs = twinProperties.get(property.name);
      const differs = other && twin && twin.alive && element.alive && (!theirs || propertyText(theirs) !== propertyText(property));
      const nameCell = h("div", { class: `ed-pname${differs ? " differs" : ""}` }, property.name, h("span", { class: "ed-kind" }, property.kind));
      if (differs) hover(nameCell, `differs from ${otherName}: ${theirs ? propertyText(theirs) : "(not set)"}`);
      return h("div", { class: "ed-prop" }, nameCell, h("div", { class: "ed-pvalue" }, propertyEditor(side, data, element, property, editable)));
    });
    const missing = other && twin && twin.alive && element.alive
      ? twin.properties.filter((p) => !element.properties.some((mine) => mine.name === p.name)) : [];

    const key = `${side}|${element.id}`;
    return h("div", { class: `ed-element${element.alive ? "" : " dead"}${state.highlight === element.id ? " hl" : ""}` },
      head,
      rows.length ? h("div", { class: "ed-props" }, rows) : h("div", { class: "muted small ed-noprops" }, "no properties"),
      missing.length ? h("div", { class: "muted small ed-noprops" }, `only in ${otherName}: ${missing.map((p) => p.name).join(", ")}`) : null,
      editable ? (state.open.has(key) ? addPropertyForm(side, data, element, key)
        : h("button", { class: "link small", onclick: () => { state.open.add(key); state.refocus = `${key}|prop`; draw(); } }, "+ property")) : null);
  }

  // ---------------------------------------------------------------- values and properties

  /** A value input with its kind; read() gives the typed value. */
  function valueControl(data, key, placeholder = "value", initialKind = "text") {
    const listId = `ed-ref-${key.replace(/[^a-zA-Z0-9]/g, "_")}`;
    const input = h("input", { type: "text", placeholder, "data-key": key });
    const kind = select(VALUE_KINDS, initialKind, (value) => {
      if (value === "reference") input.setAttribute("list", listId); else input.removeAttribute("list");
      input.placeholder = value === "reference" ? "element id" : value === "boolean" ? "true or false" : placeholder;
    });
    kind.classList.add("ed-vkind");
    kind.title = "kind of the value";
    const options = h("datalist", { id: listId }, data.elements.filter((e) => e.alive).map((e) => h("option", { value: e.id }, e.name || e.id)));
    return { input, nodes: [input, kind, options], read: () => typedValue(kind.value, input.value), filled: () => input.value.trim() !== "" };
  }

  const onEnter = (input, action) => input.addEventListener("keydown", (event) => { if (event.key === "Enter") action(); });

  const valueSpan = (value) => hover(h("span", { class: `ed-val${value.kind === "Reference" ? " ref" : ""}` }, valueText(value)), `${value.kind}: ${value.content}`);

  function propertyEditor(side, data, element, property, editable) {
    const workspace = data.workspace;
    const base = { element: element.id, property: property.name };
    const key = `${side}|${element.id}|${property.name}`;
    const send = (operation, refocus) => { state.refocus = refocus || null; apply(workspace, side, { ...base, ...operation }); };

    if (property.kind === "single") {
      if (!editable) return valueSpan(property.value);
      const input = h("input", { type: "text", value: property.value.content, "data-key": `${key}|single` });
      const set = h("button", { class: "ghost", disabled: true }, "Set");
      const save = () => {
        if (input.value === property.value.content) return;
        // The kind of the stored value is kept; a new kind needs a new property value entered through "+ property".
        send({ type: "SetProperty", value: { kind: property.value.kind, content: input.value } }, `${key}|single`);
      };
      input.addEventListener("input", () => { set.disabled = input.value === property.value.content; });
      onEnter(input, save);
      set.addEventListener("click", save);
      return [input, property.value.kind !== "String" ? h("span", { class: "ed-kind" }, property.value.kind) : null, set,
        h("button", { class: "ghost danger", title: "Unset the value", onclick: () => send({ type: "UnsetProperty" }) }, "Unset")];
    }

    if (property.kind === "set") {
      const add = editable ? valueControl(data, `${key}|add`, "new member") : null;
      const submit = () => add.filled() && send({ type: "AddSetItem", value: add.read() }, `${key}|add`);
      if (add) onEnter(add.input, submit);
      return [
        h("div", { class: "ed-chips" }, property.values.length === 0 ? h("span", { class: "muted small" }, "empty set") : property.values.map((value) =>
          h("span", { class: "ed-chip" }, valueSpan(value),
            editable ? h("button", { class: "ed-x", title: "Remove this member", onclick: () => send({ type: "RemoveSetItem", value }) }, "×") : null))),
        add ? h("div", { class: "ed-add" }, add.nodes, h("button", { class: "ghost", onclick: submit }, "Add")) : null];
    }

    if (property.kind === "map") {
      const newKey = editable ? h("input", { type: "text", placeholder: "key", size: 8, "data-key": `${key}|key` }) : null;
      const add = editable ? valueControl(data, `${key}|put`) : null;
      const submit = () => newKey.value.trim() && add.filled() && send({ type: "PutMapEntry", key: newKey.value.trim(), value: add.read() }, `${key}|key`);
      if (add) { onEnter(add.input, submit); onEnter(newKey, () => add.input.focus()); }
      return [
        property.entries.length === 0 ? h("span", { class: "muted small" }, "empty map") : h("div", { class: "ed-entries" }, property.entries.map((entry) => {
          if (!editable) return h("div", { class: "ed-entry" }, h("span", { class: "mono" }, entry.key), "→", valueSpan(entry.value));
          const input = h("input", { type: "text", value: entry.value.content, "data-key": `${key}|${entry.key}` });
          const save = () => input.value !== entry.value.content &&
            send({ type: "PutMapEntry", key: entry.key, value: { kind: entry.value.kind, content: input.value } }, `${key}|${entry.key}`);
          onEnter(input, save);
          return h("div", { class: "ed-entry" }, h("span", { class: "mono" }, entry.key), "→", input,
            h("button", { class: "ghost", onclick: save }, "Put"),
            h("button", { class: "ed-x", title: "Remove this entry", onclick: () => send({ type: "RemoveMapEntry", key: entry.key }) }, "×"));
        })),
        add ? h("div", { class: "ed-add" }, newKey, add.nodes, h("button", { class: "ghost", onclick: submit }, "Put")) : null];
    }

    // List: the chain in order. Positions are anchors ("after item X"), never indexes — that is what is synchronized.
    const aliveItems = property.items.filter((item) => !item.deleted);
    const shown = state.showDeleted ? property.items : aliveItems;
    const move = (item, after) => send({ type: "InsertListItem", item: item.item, after, value: item.value });
    const rowsOf = shown.map((item) => {
      if (item.deleted) return h("li", { class: "dead" }, hover(h("span", {}, `† ${valueText(item.value)}`), `removed item ${item.item} — a tombstone that still anchors inserts`));
      const index = aliveItems.indexOf(item);
      return h("li", {}, hover(valueSpan(item.value), `item ${item.item}`),
        editable ? h("span", { class: "ed-itembtns" },
          h("button", { class: "ed-x", title: "Move up", disabled: index === 0, onclick: () => move(item, index >= 2 ? aliveItems[index - 2].item : null) }, "↑"),
          h("button", { class: "ed-x", title: "Move down", disabled: index === aliveItems.length - 1, onclick: () => move(item, aliveItems[index + 1].item) }, "↓"),
          h("button", { class: "ed-x", title: "Remove this item", onclick: () => send({ type: "RemoveListItem", item: item.item }) }, "×")) : null);
    });
    let insert = null;
    if (editable) {
      const add = valueControl(data, `${key}|insert`, "new item");
      const position = select([["", "at the start"], ...aliveItems.map((item) => [item.item, `after “${valueText(item.value)}”`])],
        aliveItems.length ? aliveItems[aliveItems.length - 1].item : "", () => {});
      position.title = "the anchor: the item the new one is inserted after";
      const submit = () => add.filled() && send({ type: "InsertListItem", after: position.value || null, value: add.read() }, `${key}|insert`);
      onEnter(add.input, submit);
      insert = h("div", { class: "ed-add" }, add.nodes, position, h("button", { class: "ghost", onclick: submit }, "Insert"));
    }
    return [shown.length === 0 ? h("span", { class: "muted small" }, "empty list") : h("ol", { class: "ed-list" }, rowsOf), insert];
  }

  function addPropertyForm(side, data, element, key) {
    const names = [...new Set(data.elements.flatMap((e) => e.properties.map((p) => p.name)))].sort();
    const listId = `ed-names-${key.replace(/[^a-zA-Z0-9]/g, "_")}`;
    const name = h("input", { type: "text", placeholder: "property name", list: listId, "data-key": `${key}|prop`, size: 14 });
    const mapKey = h("input", { type: "text", placeholder: "key", size: 8, hidden: true });
    const kind = select([["single", "single value"], ["set", "set (unordered)"], ["map", "map"], ["list", "list (ordered)"]], "single",
      (value) => { mapKey.hidden = value !== "map"; });
    const value = valueControl(data, `${key}|value`, "first value");
    const submit = () => {
      const property = name.value.trim();
      if (!property || !value.filled() || (kind.value === "map" && !mapKey.value.trim())) return;
      const operation = { element: element.id, property, value: value.read() };
      if (kind.value === "single") operation.type = "SetProperty";
      else if (kind.value === "set") operation.type = "AddSetItem";
      else if (kind.value === "map") { operation.type = "PutMapEntry"; operation.key = mapKey.value.trim(); }
      else operation.type = "InsertListItem";
      state.refocus = `${key}|prop`;
      apply(data.workspace, side, operation);
    };
    for (const input of [name, mapKey, value.input]) onEnter(input, submit);
    return h("div", { class: "ed-add ed-addprop" }, name, kind, mapKey, value.nodes,
      h("datalist", { id: listId }, names.map((n) => h("option", { value: n }))),
      h("button", { onclick: submit }, "Add property"),
      h("button", { class: "ghost", onclick: () => { state.open.delete(key); draw(); } }, "Close"));
  }

  await draw();
}
