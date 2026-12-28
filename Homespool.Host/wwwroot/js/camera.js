// Keeps each camera view on the printer page current.
//
// The server holds the latest frame and refreshes it only while somebody is asking, so this poll is
// both how a picture is fetched and how the server learns anyone is watching. Stop polling and the
// capturing stops with it.
//
// Three states, and the distinction between them is the point rather than decoration:
//
//   capturing   nothing current yet - the server answered 204. Shows no image at all, because a
//               stale one is exactly what the age rule exists to prevent.
//   showing     a frame arrived, with its age beside it - "just now" while fresh, never "live",
//               which is the live view's word and would read as if its video were playing.
//   unavailable the camera stopped answering, or never did. Says so, rather than leaving the last
//               good frame on screen looking like now - or "capturing" on screen for as long as
//               the page is open, which is what a camera that moved to another address got.
(function () {
    "use strict";

    // What a camera view carries, and its caption where it has one.
    /**
     * @typedef {HTMLElement & {
     *     dataset: { cameraFrame: string, labelCapturing: string, labelNotAnswering: string }
     * }} CameraView
     */
    /** @typedef {HTMLElement & { dataset: { labelNow: string, labelSecondsAgo: string } }} AgeCaption */

    // Comfortably under the server's own refresh floor, so the poll is bounded by the camera rather
    // than by this. A faster interval would only ask more often for the same frame.
    const INTERVAL_MS = 2000;

    // How long without a frame before the last picture is taken down, or before a camera that has
    // sent none is given up on. Longer than one acquisition (an RTSP camera takes 2-3s) so a single
    // slow answer does not blank a working view.
    const UNAVAILABLE_AFTER_MS = 15000;

    // A pause between polls longer than this means the page stopped asking - a background tab the
    // browser has throttled, or live video holding the panel - rather than the camera failing to
    // answer. The server captures only while asked, so the camera gets its full allowance again,
    // counted from when the asking resumed.
    const ASKING_GAP_MS = 3 * INTERVAL_MS;

    // The oldest a frame can be and still read "just now". A poll asks for the next capture and is
    // answered with the last one, so a working camera's frame always arrives about one interval old,
    // and the extra second is room for the poll's own round trip on a loaded machine. Anything older
    // has missed a capture, and says how old it is.
    const FRESH_MS = INTERVAL_MS + 1000;

    /** @param {() => void} fn */
    function ready(fn) {
        if (document.readyState !== "loading") {
            fn();
        } else {
            document.addEventListener("DOMContentLoaded", fn);
        }
    }

    // Worded by the page, in its own language: the caption carries both forms.
    /**
     * @param {AgeCaption} element
     * @param {number} captured
     */
    function describeAge(element, captured) {
        const ageMs = Math.max(0, Date.now() - captured);

        if (ageMs <= FRESH_MS) {
            return element.dataset.labelNow;
        }

        return element.dataset.labelSecondsAgo.replace("{0}", String(Math.round(ageMs / 1000)));
    }

    // When the frame was taken, on this page's clock. The server keeps serving its last frame while a
    // camera is dead, so arrival says nothing about age. The age is measured against the server's own
    // Date header, not this machine's clock, so a skewed clock cannot make a frame look old or new.
    /** @param {Response} response */
    function captureTime(response) {
        const taken = Date.parse(response.headers.get("X-Frame-Captured-At") || "");
        const served = Date.parse(response.headers.get("Date") || "");

        if (isNaN(taken)) {
            return Date.now();
        }

        // Date has whole-second resolution, so the age can come out a second short; never negative.
        const age = isNaN(served) ? Date.now() - taken : Math.max(0, served - taken);
        return Date.now() - age;
    }

    // The views already bound. The drop dialog asks again whenever its camera step is shown, and a
    // second binding would poll beside the first.
    /** @type {WeakSet<CameraView>} */
    const attached = new WeakSet();

    /** @param {CameraView} view */
    function attach(view) {
        if (attached.has(view)) {
            return;
        }

        attached.add(view);

        const url = view.dataset.cameraFrame;
        const image = /** @type {HTMLImageElement} */ (view.querySelector(".camera-image"));
        const status = /** @type {HTMLElement} */ (view.querySelector(".camera-status"));
        // The status's words, and the hint beside them saying which address was tried. Only the
        // printer page's own view has either; elsewhere the words are the status itself.
        const statusText = /** @type {HTMLElement} */ (status.querySelector(".camera-status-text") || status);
        /** @type {HTMLElement | null} */
        const hint = status.querySelector(".camera-status-hint");

        // Absent where the picture has no caption - the front page's drop dialog - so everything
        // touching it checks first: touching nothing throws, and it threw at the end of the first
        // poll, before the next was scheduled, so that picture never refreshed.
        /** @type {AgeCaption | null} */
        const age = /** @type {HTMLElement} */ (view.parentElement).querySelector(".camera-age");

        /** @type {string | null} */
        let objectUrl = null;
        let lastFrameAt = 0;

        // When the current unbroken run of polling began, and when the last poll finished. Silence
        // is judged from whichever is later of this and the last frame, so a camera is only called
        // unavailable after it has actually been asked for that long.
        let askingSince = 0;
        let lastPollDoneAt = 0;
        let inFlight = false;

        // The server said, during this run of asking, that the camera was asked and did not answer.
        // Kept until a frame arrives or a new run begins rather than read off each answer alone:
        // the server stops saying so once its failure is older than a frame may be, and a camera
        // whose attempts take longer than that would otherwise flicker back to "capturing".
        let failed = false;

        // Set while camera-live.js is showing live video from the same camera. Both paths ask the
        // stream server for the same source and a poll is what schedules another capture, so polling
        // underneath a live view would pay for a picture nobody is looking at.
        let yielded = false;

        // Set while this camera is not on show - the printer page shows two places for however many
        // cameras there are, and camera-deck.js parks the rest; a view in a dialog is parked while the
        // dialog is closed. Nobody is looking, so nothing is asked for; the attribute is how a camera
        // hidden from the start knows before its first poll.
        let parked = view.hasAttribute("data-camera-parked");

        // The pending poll, so that resuming can cancel it first. Without this, resuming while one
        // is still queued leaves two chains running against the same camera for the life of the
        // page - each scheduling its own successor, so it never settles back to one. Live view makes
        // it easy, because stopping usually happens within one interval of starting.
        /** @type {number | null} */
        let timer = null;

        // Poll now rather than at the next tick. A poll already in flight is left to finish instead,
        // for the same reason as the timer above: it schedules its own successor, and a second
        // request started beside it would too.
        function resume() {
            if (timer) {
                window.clearTimeout(timer);
                timer = null;
            }

            if (!inFlight) {
                poll();
            }
        }

        // Only beside a picture: once the camera has been called unavailable its frame is gone, and
        // an age would be describing nothing.
        function showAge() {
            if (age && lastFrameAt && !yielded && !image.classList.contains("d-none")) {
                caption(describeAge(age, lastFrameAt));
            }
        }

        /** @param {string} text */
        function caption(text) {
            if (age) {
                age.textContent = text;
            }
        }

        // d-none rather than the hidden attribute, and this is not a style preference: the element
        // carries d-flex, Bootstrap's display utilities are !important, and they beat hidden - so
        // `status.hidden = true` left every message that had ever been shown painted over the
        // picture for the life of the page. camera-live.js learned this once already; this is the
        // same lesson in the other file.
        /**
         * @param {string} text
         * @param {boolean} withHint
         */
        function show(text, withHint) {
            statusText.textContent = text;

            if (hint) {
                hint.classList.toggle("d-none", !withHint);
            }

            status.classList.remove("d-none");
        }

        // Take the picture down, or say there never was one. Leaving it up is the failure this whole
        // design is about: an old photograph that looks like the present.
        function unavailable() {
            image.classList.add("d-none");
            image.removeAttribute("src");
            show(view.dataset.labelNotAnswering, failed);
            caption("");
        }

        // Hidden, and put back to what it says before anything is known: camera-live.js shows this
        // same element while it connects and when it hands the panel back, and a camera that once
        // failed would otherwise come back to it reading "not answering", address and all.
        function hideStatus() {
            status.classList.add("d-none");
            resetStatus();
        }

        // The words only, not whether they show.
        function resetStatus() {
            statusText.textContent = view.dataset.labelCapturing;

            if (hint) {
                hint.classList.add("d-none");
            }
        }

        function poll() {
            if (yielded || parked) {
                return;
            }

            const startedAt = Date.now();
            if (!lastPollDoneAt || startedAt - lastPollDoneAt > ASKING_GAP_MS) {
                askingSince = startedAt;
                failed = false;
            }

            inFlight = true;
            let capturedAt = startedAt;
            let empty = false;

            fetch(url, { cache: "no-store", credentials: "same-origin" })
                .then(function (response) {
                    if (response.status === 204) {
                        // Asked for, not ready yet.
                        empty = true;
                        return null;
                    }

                    if (response.status === 502) {
                        // Asked for, and the camera did not answer. Which of the two the page shows
                        // is decided below.
                        empty = true;
                        failed = true;
                        return null;
                    }

                    if (!response.ok) {
                        throw new Error("status " + response.status);
                    }

                    capturedAt = captureTime(response);
                    return response.blob();
                })
                .then(function (blob) {
                    if (!blob || yielded || parked) {
                        return;
                    }

                    // With no caption to say how old it is, an old picture would pass for the present.
                    if (!age && Date.now() - capturedAt > FRESH_MS) {
                        return;
                    }

                    const next = URL.createObjectURL(blob);

                    // Revoke only after the new one is showing, or the image blinks empty between
                    // frames.
                    const previous = objectUrl;
                    image.src = next;
                    // A class rather than the hidden attribute: Bootstrap's display utilities carry
                    // !important and beat it, which showed as the alt text sitting in an empty panel.
                    image.classList.remove("d-none");
                    objectUrl = next;

                    if (previous) {
                        URL.revokeObjectURL(previous);
                    }

                    lastFrameAt = capturedAt;
                    failed = false;
                    hideStatus();
                })
                .catch(function () {
                    // Network or server failure. Left to the staleness check below rather than
                    // blanking immediately - one failed poll is not an unavailable camera.
                })
                .then(function () {
                    inFlight = false;
                    lastPollDoneAt = Date.now();

                    // A poll already in flight when the live view took over would otherwise finish
                    // here and write its own caption over the live one - and its stale branch removes
                    // the img's src, which is the live stream's source. That is how a picture came to
                    // sit under "Camera not answering" beside "live". A parked view has nothing to say
                    // either, and unparking it starts the next poll.
                    if (yielded || parked) {
                        return;
                    }

                    // Judged whether or not a frame has ever arrived. A camera that has sent none
                    // is given up on after the same silence as one that stopped, measured from when
                    // the asking began.
                    const silentSince = Math.max(lastFrameAt, askingSince);
                    const stale = Date.now() - silentSince > UNAVAILABLE_AFTER_MS;
                    const showing = !image.classList.contains("d-none");

                    if (stale || (failed && !showing)) {
                        // A picture still on screen is left to the silence rule above even once
                        // the server says the camera failed: one failed attempt is not an
                        // unavailable camera, and that frame carries its true age meanwhile. With
                        // nothing on screen there is nothing to protect, and waiting would only
                        // keep "capturing" up over a camera already known not to answer.
                        unavailable();
                    } else if (lastFrameAt) {
                        // Through the guard, not around it: a live view that has just ended
                        // takes its picture down, and until a still replaces it the last frame's
                        // age would describe something nobody can see.
                        showAge();
                    } else if (empty) {
                        show(view.dataset.labelCapturing, false);
                    }

                    timer = window.setTimeout(poll, INTERVAL_MS);
                });
        }

        // Ends the listeners that are not on the view itself, once the view has left the page.
        const removed = new AbortController();

        // Polling carries on while the tab is hidden, so a page left open has a picture the moment
        // anybody looks at it. The browser throttles a background tab's timers, though, so the frame
        // on screen can be well over a minute old by then: its age is corrected at once rather than
        // at the end of the next poll - it last said "just now" - and a fresh one is asked for now.
        document.addEventListener("visibilitychange", function () {
            if (!document.hidden) {
                showAge();
                resume();
            }
        }, { signal: removed.signal });

        // Live video has taken over this panel. The last frame is deliberately left where it is
        // rather than blanked: the live view puts its own picture over the top, and if it never
        // manages to, what comes back is a still whose age is still being judged by the rule below.
        view.addEventListener("camera-live-started", function () {
            yielded = true;

            // The live view shows the status while it connects, as "capturing" - which a camera that
            // was not answering a moment ago must not still say.
            resetStatus();
        });

        view.addEventListener("camera-live-stopped", function () {
            if (yielded) {
                yielded = false;
                resume();
            }
        });

        function park() {
            parked = true;

            if (timer) {
                window.clearTimeout(timer);
                timer = null;
            }

            // With no caption to give its age the picture goes too: the dialogs ask whether the sheet
            // is clear, and coming back to this one would answer with the past.
            if (!age) {
                lastFrameAt = 0;
                image.classList.add("d-none");
                image.removeAttribute("src");

                if (objectUrl) {
                    URL.revokeObjectURL(objectUrl);
                    objectUrl = null;
                }

                show(view.dataset.labelCapturing, false);
            }
        }

        view.addEventListener("camera-parked", park);

        // Back on show. Its last frame may be minutes old by now, so the age is put right at once,
        // as for a tab coming back to the front, and a fresh picture asked for.
        function unpark() {
            if (parked) {
                parked = false;
                showAge();
                resume();
            }
        }

        view.addEventListener("camera-unparked", unpark);

        const dialog = view.closest(".modal");

        if (dialog) {
            dialog.addEventListener("show.bs.modal", function () {
                // The drop dialog stays while its content is replaced on every drop, and the view that
                // was in it is then nobody's.
                if (view.isConnected) {
                    unpark();
                } else {
                    removed.abort();
                }
            }, { signal: removed.signal });

            dialog.addEventListener("hidden.bs.modal", park, { signal: removed.signal });
        }

        poll();
    }

    /** @param {ParentNode} root */
    function attachWithin(root) {
        /** @type {NodeListOf<CameraView>} */
        const views = (root || document).querySelectorAll("[data-camera-frame]");

        for (let i = 0; i < views.length; i++) {
            attach(views[i]);
        }
    }

    // Exposed for views that arrive after load. The front page's drop dialog is fetched when
    // somebody drops a file on a tile, so its camera does not exist at DOMContentLoaded and would
    // otherwise sit at "capturing" for ever - which is worse than no picture, because the question
    // above it asks whether the sheet is clear.
    //
    // A named hook rather than a MutationObserver watching the whole document: one caller, one line,
    // and nothing running when nobody is dropping anything.
    window.homespoolCameras = { attachWithin: attachWithin };

    ready(function () {
        attachWithin(document);
    });
})();
