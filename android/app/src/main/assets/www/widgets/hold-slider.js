// fork patch: every slider on the panel waits for the same hold as the media position bar (holdDrag, #881) before it
// moves, so a quick page swipe that starts on a slider turns the page instead of changing a light, a volume or a fader.
// Each range input is wrapped as it appears in a span that takes its classes (so it keeps its place and size) and a cover
// over it that holdDrag drives; the input itself then takes no pointer, as the media widget's volume does.
// The cover sets the value and fires the input's own pointerdown / input / change / pointerup events, so the widgets'
// code runs as before. A mouse drags at once; the keyboard still reaches the input.
import { holdDrag } from './basic.js';

const SKIP = '.vol-slide'; // the media widget's volume already has its own cover
const THUMB = 16;

function valueAt(input, x, y) {
  const r = input.getBoundingClientRect(), cs = getComputedStyle(input);
  const vertical = cs.writingMode.startsWith('vertical') || cs.writingMode.startsWith('sideways');
  const along = vertical ? y - r.top : x - r.left, length = vertical ? r.height : r.width;
  let f = Math.min(1, Math.max(0, (along - THUMB / 2) / Math.max(1, length - THUMB)));
  if (cs.direction === 'rtl') f = 1 - f; // vertical-lr + rtl: the low end at the bottom; horizontal rtl: on the right
  const min = Number(input.min || 0), max = Number(input.max || 100), step = input.step === 'any' ? 0 : Number(input.step || 1);
  let v = min + f * (max - min);
  if (step > 0) v = min + Math.round((v - min) / step) * step;
  return String(Math.min(max, Math.max(min, Number(v.toFixed(6)))));
}

function wrap(input) {
  if (input._holdWrap) {
    // the widget moved the input itself (a re-append): bring its cover back around it
    if (input.parentElement !== input._holdWrap) { input.replaceWith(input._holdWrap); input._holdWrap.prepend(input); }
    return;
  }
  const box = document.createElement('span'), guard = document.createElement('span');
  const sync = () => { box.className = input.className + ' hold-slider'; box.hidden = input.hidden; };
  sync();
  new MutationObserver(sync).observe(input, { attributes: true, attributeFilter: ['class', 'hidden'] });
  guard.className = 'hold-slider-guard';
  guard.setAttribute('aria-hidden', 'true');
  input._holdWrap = box;
  input.replaceWith(box);
  box.append(input, guard);
  let before = null;
  const fire = (type) => input.dispatchEvent(new Event(type, { bubbles: true }));
  const set = (x, y) => { const v = valueAt(input, x, y); if (v !== input.value) { input.value = v; fire('input'); } };
  holdDrag(guard, {
    start: (x, y) => {
      if (input.disabled || !input.isConnected) return false;
      before = input.value;
      fire('pointerdown');
      set(x, y);
    },
    move: set,
    end: () => { if (before !== null && input.value !== before) fire('change'); before = null; fire('pointerup'); },
    cancel: () => {
      if (before !== null && input.value !== before) { input.value = before; fire('input'); }
      before = null;
      fire('pointercancel');
    },
  });
}

function scan(root) {
  if (root.nodeType !== 1) return;
  const found = root.matches('input[type="range"]') ? [root] : root.querySelectorAll('input[type="range"]');
  for (const input of found) if (!input.closest(SKIP)) wrap(input);
}

new MutationObserver((records) => { for (const r of records) for (const n of r.addedNodes) scan(n); })
  .observe(document.documentElement, { childList: true, subtree: true });
