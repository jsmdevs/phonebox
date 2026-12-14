// fork: whether the widget is on screen now (the panel also keeps the pages next to the one showing up to date; there
// Gemini waits: the agent answers "deferred" and the widget asks again once it comes into view)
export function onScreen(el) {
  const r = el.getBoundingClientRect();
  return r.width > 0 && r.height > 0 && r.right > 1 && r.left < innerWidth - 1 && r.bottom > 1 && r.top < innerHeight - 1;
}
/** Calls fn each time el comes into view (nothing without IntersectionObserver: then every widget counts as on screen). */
export function whenInView(el, fn) {
  if (typeof IntersectionObserver !== 'function') return;
  new IntersectionObserver((entries) => { if (entries.some((e) => e.isIntersecting)) fn(); }).observe(el);
}
