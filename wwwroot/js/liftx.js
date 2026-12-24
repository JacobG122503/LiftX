// Browser glue for LiftX: storage, saving to Files, sounds, wake lock, PWA hints.
(function () {
    'use strict';
    const L = {};

    // ── localStorage (namespaced "liftx:" because every github.io repo shares one origin) ──
    L.get = function (key) {
        try { return localStorage.getItem(key); } catch (e) { return null; }
    };
    L.set = function (key, value) {
        try { localStorage.setItem(key, value); return true; }
        catch (e) { console.error('LiftX: could not save', key, e); return false; }
    };
    L.remove = function (key) {
        try { localStorage.removeItem(key); } catch (e) { }
    };
    L.requestPersist = function () {
        try { if (navigator.storage && navigator.storage.persist) navigator.storage.persist(); } catch (e) { }
    };

    L.applyTheme = function (bg, accent) {
        window.__liftxTheme(bg, accent);
    };

    // ── Swipe a set row left to delete it ──
    // Each row (.swipe > .set-row) follows your finger over a red Delete button behind it.
    // Let go past the halfway point (or flick) and it deletes; past the button's width it stays open
    // and the button deletes on tap; anything less snaps back. Vertical drags scroll as usual.
    // Runs in JS so the row moves every frame without re-rendering the lift.
    const SWIPE_OPEN = 92;        // px the row rests at when left open
    let swipeOpen = null;         // the one row left open, across all exercise cards

    function swipeSet(w, x, animate) {
        const row = w.querySelector('.set-row');
        if (!row) return;
        const width = w.offsetWidth || 1;
        w.classList.toggle('swipe-anim', !!animate);
        w.classList.add('swipe-active');
        w.classList.toggle('swipe-armed', -x > width * 0.5);
        row.style.transform = x ? 'translate3d(' + x + 'px,0,0)' : '';
        w.style.setProperty('--reveal', Math.max(0, -x) + 'px');
        w.style.setProperty('--p', Math.min(1, -x / SWIPE_OPEN).toFixed(3));
    }
    function swipeClose(w) {
        if (!w) return;
        if (swipeOpen === w) swipeOpen = null;
        swipeSet(w, 0, true);
        clearTimeout(w.__swipeT);
        w.__swipeT = setTimeout(function () {
            if (swipeOpen !== w && !w.__removing) w.classList.remove('swipe-active', 'swipe-anim', 'swipe-armed');
        }, 300);
    }
    function swipeRemove(w, ref) {
        if (w.__removing) return;
        w.__removing = true;
        if (swipeOpen === w) swipeOpen = null;
        clearTimeout(w.__swipeT);
        // 1. the row slides the rest of the way off, 2. the gap closes, 3. the set is deleted
        swipeSet(w, -w.offsetWidth, true);
        w.classList.add('swipe-armed');
        setTimeout(function () {
            w.style.height = w.offsetHeight + 'px';
            void w.offsetHeight;
            w.classList.add('swipe-collapse');
            w.style.height = '0px';
            setTimeout(function () {
                const idx = parseInt(w.dataset.idx, 10);
                ref.invokeMethodAsync('SwipeDelete', idx).then(function () {
                    // Still here (the set couldn't be deleted): put it back
                    if (w.isConnected) {
                        w.__removing = false;
                        w.classList.remove('swipe-collapse');
                        w.style.height = '';
                        swipeClose(w);
                    }
                });
            }, 230);
        }, 210);
    }

    // Tapping anywhere outside the open row closes it
    document.addEventListener('touchstart', function (e) {
        if (swipeOpen && !swipeOpen.contains(e.target)) swipeClose(swipeOpen);
    }, { capture: true, passive: true });

    L.swipeRows = function (root, ref) {
        if (!root || root.__swipe) return;
        root.__swipe = true;
        let w = null, sx = 0, sy = 0, base = 0, x = 0, mode = null, lastX = 0, lastT = 0, v = 0;

        root.addEventListener('touchstart', function (e) {
            w = null;
            if (e.touches.length !== 1) return;
            const hit = e.target.closest && e.target.closest('.swipe');
            if (!hit || hit.__removing || e.target.closest('.swipe-del')) return;
            w = hit;
            sx = lastX = e.touches[0].clientX;
            sy = e.touches[0].clientY;
            lastT = e.timeStamp;
            base = x = swipeOpen === w ? -SWIPE_OPEN : 0;
            mode = null;
            v = 0;
        }, { passive: true });

        root.addEventListener('touchmove', function (e) {
            if (!w) return;
            const t = e.touches[0], dx = t.clientX - sx, dy = t.clientY - sy;
            if (!mode) {
                if (Math.abs(dx) < 8 && Math.abs(dy) < 8) return;
                // Only a mostly sideways drag swipes (leftward, or rightward to close an open row)
                mode = Math.abs(dx) > Math.abs(dy) * 1.2 && (dx < 0 || base < 0) ? 'x' : 'y';
                if (mode === 'y') { w = null; return; }
                sx = t.clientX; // start from here so the row doesn't jump by the 8px dead zone
                clearTimeout(w.__swipeT);
            }
            e.preventDefault();
            const raw = base + (t.clientX - sx);
            // Rubber band past the right edge, free to the left
            x = raw > 0 ? raw * 0.2 : raw;
            const dt = e.timeStamp - lastT;
            if (dt > 0) v = 0.7 * ((t.clientX - lastX) / dt) + 0.3 * v;
            lastX = t.clientX;
            lastT = e.timeStamp;
            swipeSet(w, Math.min(0, x), false);
        }, { passive: false });

        function end() {
            if (!w || mode !== 'x') { w = null; return; }
            const el = w, width = el.offsetWidth;
            w = null;
            el.__swiped = Date.now();
            if (-x > width * 0.5 || (v < -1.1 && -x > 40)) swipeRemove(el, ref);
            else if ((-x > SWIPE_OPEN * 0.55 && v < 0.3) || v < -0.35) {
                if (swipeOpen && swipeOpen !== el) swipeClose(swipeOpen);
                swipeOpen = el;
                swipeSet(el, -SWIPE_OPEN, true);
            }
            else swipeClose(el);
        }
        root.addEventListener('touchend', end, { passive: true });
        root.addEventListener('touchcancel', function () { if (w) { const el = w; w = null; swipeClose(el); } }, { passive: true });

        // Capture phase, so this runs before Blazor's handlers: the Delete button deletes,
        // and a tap that ends a swipe (or lands on an open row) doesn't also press a box
        root.addEventListener('click', function (e) {
            const el = e.target.closest && e.target.closest('.swipe');
            if (!el) return;
            if (e.target.closest('.swipe-del')) {
                e.stopPropagation();
                e.preventDefault();
                swipeRemove(el, ref);
            } else if ((el.__swiped && Date.now() - el.__swiped < 350) || swipeOpen === el) {
                e.stopPropagation();
                e.preventDefault();
                if (swipeOpen === el) swipeClose(el);
            }
        }, true);
    };

    // ── Save to Files ──
    // iOS web apps can't overwrite a file directly, so we hand the file to the share sheet,
    // where "Save to Files" lets you pick the folder and replace the old copy.
    // Must run inside the tap that triggered it.
    L.saveFile = async function (storageKey, fileName) {
        const json = L.get(storageKey);
        if (!json) return 'error';
        const name = fileName || 'LiftX-data.json';
        const file = new File([json], name, { type: 'application/json' });

        if (navigator.canShare && navigator.share) {
            let canShareFile = false;
            try { canShareFile = navigator.canShare({ files: [file] }); } catch (e) { }
            if (canShareFile) {
                try {
                    await navigator.share({ files: [file] });
                    return 'shared';
                } catch (e) {
                    if (e && e.name === 'AbortError') return 'cancelled';
                    console.warn('LiftX: share failed, falling back to download', e);
                }
            }
        }

        try {
            const url = URL.createObjectURL(file);
            const a = document.createElement('a');
            a.href = url;
            a.download = name;
            document.body.appendChild(a);
            a.click();
            a.remove();
            setTimeout(function () { URL.revokeObjectURL(url); }, 10000);
            return 'downloaded';
        } catch (e) {
            console.error(e);
            return 'error';
        }
    };

    // ── Rest timer beep ──
    // iOS only plays audio after a tap. Turning audio on is slow the first time (it made the first
    // check of a lift stutter), so it happens on your first tap anywhere — usually START — instead
    // of in the middle of the check animation. Once it's on, unlockAudio() returns straight away.
    let audioCtx = null;
    function createAudio() {
        if (audioCtx) return;
        try {
            const AC = window.AudioContext || window.webkitAudioContext;
            if (AC) audioCtx = new AC();
        } catch (e) { audioCtx = null; }
    }
    L.unlockAudio = function () {
        try {
            createAudio();
            if (!audioCtx || audioCtx.state === 'running') return;
            audioCtx.resume();
            const o = audioCtx.createOscillator();
            const g = audioCtx.createGain();
            g.gain.value = 0;
            o.connect(g).connect(audioCtx.destination);
            o.start();
            o.stop(audioCtx.currentTime + 0.01);
        } catch (e) { }
    };
    document.addEventListener('touchend', L.unlockAudio, { capture: true, passive: true });
    document.addEventListener('click', L.unlockAudio, true);
    // Build it (still silent and paused) shortly after the app opens, so even the first tap only has to resume it
    setTimeout(createAudio, 2500);
    L.beep = function () {
        try { if (navigator.vibrate) navigator.vibrate([200, 100, 200]); } catch (e) { }
        if (!audioCtx) return;
        try {
            if (audioCtx.state === 'suspended') audioCtx.resume();
            const t0 = audioCtx.currentTime + 0.02;
            [0, 0.22, 0.44].forEach(function (dt, i) {
                const o = audioCtx.createOscillator();
                const g = audioCtx.createGain();
                o.type = 'sine';
                o.frequency.value = i === 2 ? 1320 : 880;
                g.gain.setValueAtTime(0.0001, t0 + dt);
                g.gain.exponentialRampToValueAtTime(0.6, t0 + dt + 0.02);
                g.gain.exponentialRampToValueAtTime(0.0001, t0 + dt + 0.18);
                o.connect(g).connect(audioCtx.destination);
                o.start(t0 + dt);
                o.stop(t0 + dt + 0.2);
            });
        } catch (e) { }
    };

    // ── Keep the screen awake during a lift ──
    let wantLock = false;
    let lock = null;
    async function acquireLock() {
        if (!wantLock || lock || !('wakeLock' in navigator) || document.visibilityState !== 'visible') return;
        try {
            lock = await navigator.wakeLock.request('screen');
            lock.addEventListener('release', function () { lock = null; });
        } catch (e) { lock = null; }
    }
    L.setWakeLock = function (on) {
        wantLock = !!on;
        if (wantLock) acquireLock();
        else if (lock) { lock.release().catch(function () { }); lock = null; }
    };
    document.addEventListener('visibilitychange', function () {
        if (document.visibilityState === 'visible') acquireLock();
    });

    // ── Custom keypad: scroll the box being edited so it sits inside the visible part of the lift ──
    // The lift scrolls in .wk-scroll (not the page), and that box already ends where the keypad starts.
    L.revealAboveKeypad = function () {
        requestAnimationFrame(function () {
            const el = document.querySelector('.set-input.editing');
            const sc = document.querySelector('.wk-scroll');
            if (!el || !sc) return;
            const r = el.getBoundingClientRect();
            const box = sc.getBoundingClientRect();
            const limit = box.bottom - 16;
            const top = box.top + 12;
            if (r.bottom > limit) sc.scrollBy({ top: r.bottom - limit, behavior: 'smooth' });
            else if (r.top < top) sc.scrollBy({ top: r.top - top, behavior: 'smooth' });
        });
    };

    // ── Misc UI helpers ──
    L.scrollTop = function () {
        window.scrollTo(0, 0);
        const sc = document.querySelector('.wk-scroll');
        if (sc) sc.scrollTop = 0;
    };
    L.scrollToBottom = function () {
        requestAnimationFrame(function () { window.scrollTo(0, document.documentElement.scrollHeight); });
    };
    L.focusEnd = function (id) {
        const el = document.getElementById(id);
        if (!el) return;
        el.focus();
        const n = (el.value || '').length;
        try { el.setSelectionRange(n, n); } catch (e) { }
    };
    L.focus = function (id) {
        const el = document.getElementById(id);
        if (!el) return;
        el.focus();
        if (el.select) el.select();
    };

    // ── Play an entrance animation when it scrolls into view, not while it's still off screen ──
    // Adds .seen to the element once; the CSS keeps its animations paused until then.
    const seenObserver = 'IntersectionObserver' in window ? new IntersectionObserver(function (entries) {
        entries.forEach(function (e) {
            if (!e.isIntersecting) return;
            e.target.classList.add('seen');
            seenObserver.unobserve(e.target);
        });
    }, { threshold: 0.6 }) : null;
    L.playWhenSeen = function (el) {
        if (!el || !el.classList) return;
        if (seenObserver) seenObserver.observe(el); else el.classList.add('seen');
    };

    // ── PWA install hint ──
    L.isStandalone = function () {
        return window.matchMedia('(display-mode: standalone)').matches || window.navigator.standalone === true;
    };
    L.isMobile = function () { return /Android|iPhone|iPad|iPod/i.test(navigator.userAgent); };
    L.getBrowser = function () {
        const ua = navigator.userAgent;
        if (/iPad|iPhone|iPod/.test(ua)) {
            if (/CriOS/.test(ua)) return 'ios-chrome';
            if (/FxiOS/.test(ua)) return 'ios-firefox';
            if (/EdgiOS/.test(ua)) return 'ios-edge';
            return 'ios-safari';
        }
        if (/Android/.test(ua)) return 'android';
        return 'desktop';
    };

    window.liftx = L;
})();
