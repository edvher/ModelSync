// ModelSync frontend — shared UI helpers: element construction, API access,
// formatting, the pointer tooltip and hash-route parameters.
// No framework, no build step; every view module imports from here.

// ------------------------------------------------------------------ helpers

/** Creates a DOM element: h("div", {class: "card", onclick: fn}, child, "text", [more]). */
export function h(tag, attrs, ...children) {
  const svgTags = new Set(["svg", "g", "path", "circle", "rect", "line", "text", "title", "polyline", "tspan"]);
  const node = svgTags.has(tag)
    ? document.createElementNS("http://www.w3.org/2000/svg", tag)
    : document.createElement(tag);
  for (const [key, value] of Object.entries(attrs || {})) {
    if (value === null || value === undefined || value === false) continue;
    if (key.startsWith("on")) node.addEventListener(key.slice(2), value);
    else if (key === "class") node.setAttribute("class", value);
    else if (key === "html") node.innerHTML = value;
    else node.setAttribute(key, value === true ? "" : value);
  }
  const append = (child) => {
    if (child === null || child === undefined || child === false) return;
    if (Array.isArray(child)) child.forEach(append);
    else node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  };
  children.forEach(append);
  return node;
}

export const api = {
  async get(url) {
    const response = await fetch(url);
    const body = await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(body.error || `${response.status} ${response.statusText}`);
    return body;
  },
  async post(url, payload) {
    const response = await fetch(url, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: payload === undefined ? undefined : JSON.stringify(payload),
    });
    const body = await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(body.error || `${response.status} ${response.statusText}`);
    return body;
  },
  async del(url) {
    const response = await fetch(url, { method: "DELETE" });
    const body = await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(body.error || `${response.status} ${response.statusText}`);
    return body;
  },
};

/** The eight categorical series slots, always assigned in this fixed order (never cycled). */
export const SERIES = [1, 2, 3, 4, 5, 6, 7, 8].map((i) => `var(--series-${i})`);
export const seriesColor = (index) => (index >= 0 && index < SERIES.length ? SERIES[index] : "var(--neutral-mark)");

export const fmt = {
  int: (n) => (n === null || n === undefined ? "–" : Number(n).toLocaleString("en-US")),
  pct: (x) => (x === null || x === undefined ? "n/a" : `${(x * 100).toFixed(1)}%`),
  short: (id) => (id ? String(id).slice(0, 8) : "–"),
};

export const badge = (text, kind = "") => h("span", { class: `badge ${kind}` }, text);

export function pageHead(title, lede, ...actions) {
  return h("div", { class: "page-head" },
    h("div", {}, h("h1", {}, title), lede ? h("p", { class: "lede" }, lede) : null),
    h("div", { class: "row" }, actions));
}

export function field(label, control) {
  return h("label", { class: "field" }, label, control);
}

export function select(options, value, onchange) {
  const element = h("select", { onchange: (event) => onchange(event.target.value) },
    options.map((option) => {
      const [id, text] = Array.isArray(option) ? option : [option, option];
      return h("option", { value: id, selected: String(id) === String(value) }, text);
    }));
  return element;
}

export function opList(operations, hot = new Set()) {
  if (!operations.length) return h("div", { class: "empty" }, "No operations.");
  return h("ul", { class: "oplist" }, operations.map((op) =>
    h("li", { class: hot.has(op.id) ? "hot" : "", "data-op": op.id },
      h("span", { class: "opid" }, op.id), h("span", {}, op.text))));
}

// Tooltip shared by every chart and graph: pointer-following, never blocks the mark.
const tip = document.getElementById("tooltip");
export function hover(node, text) {
  node.addEventListener("mousemove", (event) => {
    tip.hidden = false;
    tip.textContent = typeof text === "function" ? text() : text;
    const pad = 14;
    const rect = tip.getBoundingClientRect();
    const x = Math.min(event.clientX + pad, window.innerWidth - rect.width - 8);
    const y = Math.min(event.clientY + pad, window.innerHeight - rect.height - 8);
    tip.style.left = `${x}px`;
    tip.style.top = `${y}px`;
  });
  node.addEventListener("mouseleave", () => { tip.hidden = true; });
  return node;
}

export function loading(text = "Loading…") {
  return h("div", { class: "empty" }, text);
}

export function errorBanner(error) {
  return h("div", { class: "banner bad" }, h("strong", {}, "Something went wrong. "), error.message || String(error));
}

/** Set by app.js: re-renders the current route. */
export const hooks = { render: () => {} };

/** Reads and writes the query part of the hash route (#/lab?case=ov4&method=…). */
export const route = {
  get params() {
    const query = location.hash.split("?")[1] || "";
    return Object.fromEntries(new URLSearchParams(query));
  },
  set(name, params) {
    const query = new URLSearchParams(Object.fromEntries(Object.entries(params).filter(([, v]) => v !== undefined && v !== null && v !== ""))).toString();
    const next = `#/${name}${query ? "?" + query : ""}`;
    if (location.hash === next) hooks.render();
    else location.hash = next;
  },
};

export function tile(label, value, note) {
  return h("div", { class: "tile" }, h("div", { class: "label" }, label), h("div", { class: "value" }, value), note ? h("div", { class: "note" }, note) : null);
}
