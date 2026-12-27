// Please see documentation at https://docs.microsoft.com/aspnet/core/client-side/bundling-and-minification
// for details on configuring this project to bundle and minify static web assets.

// Picking a file, by drop or through the picker, uploads it as soon as it is chosen - the button
// stays for when this script never runs, but nobody has to reach for it otherwise. The objection
// window this skips would have cost a press on every intended upload to save an accidental one, and
// a file that lands in your own tree is one you can delete; the printer page's drop box answers that
// question separately because a drop straight onto a *printer* is not equally cheap.
(function () {
    "use strict";

    // The firmware page leaves out uploadConfirmBatch, since its cap of one means it is never asked, and
    // the files page leaves out uploadMax.
    /**
     * @type {HTMLElement & {
     *     dataset: { uploadProgress: string, uploadTooMany: string, uploadConfirmBatch?: string, uploadMax?: string }
     * } | null}
     */
    const zone = document.querySelector("[data-upload-dropzone]");

    if (!zone) {
        return;
    }

    /** @type {HTMLInputElement | null} */
    const input = zone.querySelector("input[type=file]");

    if (!input) {
        return;
    }

    /** @param {Event} event */
    function suppress(event) {
        // Without both of these the browser navigates to the dropped file, and the page is gone.
        event.preventDefault();
        event.stopPropagation();
    }

    // Substitutes into a resource string the localiser rendered unformatted - {0}, {1}, {2} - the
    // same placeholder syntax IStringLocalizer itself uses server-side, so a translator sees one
    // convention rather than two. The count or name being placed is only known once a drop happens,
    // which is after the page has already rendered.
    /**
     * @param {string} template
     * @param {...(string | number)} values
     */
    function format(template, ...values) {
        return template.replace(/\{(\d+)\}/g, function (match, index) {
            const value = values[Number(index)];

            return value === undefined ? match : String(value);
        });
    }

    ["dragenter", "dragover"].forEach(function (name) {
        zone.addEventListener(name, function (event) {
            suppress(event);
            zone.classList.add("upload-dropzone-active");
        });
    });

    ["dragleave", "dragend", "drop"].forEach(function (name) {
        zone.addEventListener(name, function (event) {
            suppress(event);
            zone.classList.remove("upload-dropzone-active");
        });
    });

    // The picker only ever hands back one file - there is no `multiple` on the input - so this is
    // the whole submit path for it. requestSubmit rather than submit: it runs the form's own
    // validation and fires the submit event, where submit() silently skips both. The fallback is for
    // a browser without it, where skipping validation is better than a choice that does nothing.
    input.addEventListener("change", function () {
        if (!input.form) {
            return;
        }

        if (input.form.requestSubmit) {
            input.form.requestSubmit();
        } else {
            input.form.submit();
        }
    });

    // A drop can carry more files than the picker ever could, so it gets its own path: post each
    // one to the same handler in turn, then reload once. Sequential rather than concurrent because
    // the handler holds one pending-conflict slot at a time - two uploads racing each other through
    // it would let the second's answer clobber the first's before anyone saw the question.
    //
    // A zone may lower the cap with data-upload-max. The firmware page sets 1: an image is a thing you
    // install, not a batch, so a drop of several is refused with the zone's own sentence rather than
    // asked about - the confirm below is never reached there.
    const MAX_DROPPED_FILES = 16;
    const maxFiles = Number(zone.dataset.uploadMax) || MAX_DROPPED_FILES;

    /** @param {FileList} files */
    const uploadDropped = function (files) {
        const form = input.form;

        if (!form) {
            return;
        }

        const status = document.createElement("p");

        status.className = "text-body-secondary small mb-0 mt-2";
        zone.appendChild(status);

        let index = 0;

        const next = function () {
            if (index >= files.length) {
                // Reloading rather than patching the table in place is what lets the redirect this
                // POST already produces - the file list, the flash message, a held conflict waiting
                // on Replace/Discard - render exactly as it would have for an ordinary form post.
                window.location.reload();

                return;
            }

            const file = files[index];

            index += 1;
            status.textContent = format(zone.dataset.uploadProgress, index, files.length, file.name);

            // Built from the real form so the antiforgery field and the route values it already
            // carries - sort, printer, handler - travel with it unchanged; only the file differs
            // from what a native submit would have sent.
            const body = new FormData(form);

            body.set("file", file);

            // redirect: "manual" because the handler answers with a redirect carrying its flash
            // message and any held Replace/Discard question in TempData, which the next GET consumes.
            // Letting fetch follow it would spend that GET here, on a response nobody renders, and
            // leave the reload with nothing to show. Not following it leaves the TempData cookie (set
            // on the redirect response itself) for the reload to read. With several files, the last
            // file's message is the one shown.
            fetch(form.action, { method: "POST", body: body, credentials: "same-origin", redirect: "manual" })
                .catch(function () {
                    // One file failing to reach the server is not a reason to abandon the rest.
                })
                .then(next, next);
        };

        next();
    };

    zone.addEventListener("drop", function (event) {
        if (!event.dataTransfer || event.dataTransfer.files.length === 0) {
            return;
        }

        const dropped = event.dataTransfer.files;

        // One file is unambiguous and goes straight through, same as the picker. More than one asks
        // first - a multi-file drop is easier to do by accident than a single one, and confirming
        // once is cheap next to discovering only afterwards that a whole folder went up.
        if (dropped.length === 1) {
            uploadDropped(dropped);

            return;
        }

        // Past the cap this refuses outright rather than offering a partial upload: silently
        // keeping sixteen out of however many were dropped is its own kind of surprise, and asking
        // "upload sixteen and skip the rest?" only invites picking a number nobody chose.
        if (dropped.length > maxFiles) {
            window.alert(format(zone.dataset.uploadTooMany, maxFiles, dropped.length));

            return;
        }

        // A zone that gives no question is not asked one, as with data-confirm below.
        const question = zone.dataset.uploadConfirmBatch;

        if (question === undefined || window.confirm(format(question, dropped.length))) {
            uploadDropped(dropped);
        }
    });
})();

// A form that asks before it posts, with the question already written out in a data- attribute.
//
// It lives here rather than in an inline onsubmit because the question names a file, and a file name
// is somebody's input. An onsubmit attribute is JavaScript source: Razor encodes what it renders for
// HTML, which is the only thing it can do, and an apostrophe survives that encoding intact - so a
// file called x');alert(document.cookie).gcode closed the confirm's string literal and ran the rest
// with the reader's session. The name need not have come from the reader: an API token scoped to
// nothing but
// uploading is enough to put a file in their store, which turns a slicer's credential into a way to
// reach the account that issued it. Read out of dataset the same name is a string and stays one.
//
// A browser that never runs this deletes without asking, which is the right way for it to fail.
// Withholding the submit until the script has run would break Delete outright for anyone it never
// reached - a worse outcome than losing a confirmation for an action the page's own button asked
// for, and one they cannot diagnose.
//
// Listened for on the document rather than on each form, because some of these forms arrive after
// the page has loaded: live-region.js replaces a polled region's markup, and a listener attached to
// the form it replaced goes with it - the printer page's cancel-object buttons would have posted
// without asking from the first refresh on. A submit bubbles, so one listener here sees every form
// that is on the page when it is pressed.
(function () {
    "use strict";

    document.addEventListener("submit", function (event) {
        const form = event.target;

        if (!(form instanceof HTMLFormElement) || form.dataset.confirm === undefined) {
            return;
        }

        if (!window.confirm(form.dataset.confirm)) {
            event.preventDefault();
        }
    });
})();

// The Files page's printer selector submits itself on change. Without this the <select> shows a new
// choice the moment it is picked - that part is the browser, free - but the row buttons below it
// were rendered against the *previous* selection and stay pointed at it until something reloads the
// page, so a file dropped straight after picking a different printer would go to the one you just
// moved away from. Once the change submits, Save has nothing left to do and is hidden; it stays in
// the markup as the fallback for when this never runs.
//
// The submit is not the whole job. It is a navigation, and a click landing before the new page
// arrives would post the printer that was selected a moment ago - the same mistake, arriving by a
// narrower door. So the row forms are repointed first, in the same handler, and a click during that
// window acts on what the box says.
(function () {
    "use strict";

    /** @type {HTMLFormElement | null} */
    const form = document.querySelector("[data-printer-select]");

    if (!form) {
        return;
    }

    const select = form.querySelector("select");

    if (!select) {
        return;
    }

    /** @type {HTMLElement | null} */
    const save = form.querySelector("[data-printer-select-submit]");

    if (save) {
        save.hidden = true;
    }

    // The parameter the selection travels under is whatever the <select> is named, read rather than
    // written down here: a rename on the page then carries this with it instead of leaving a script
    // that still loads, still binds, and quietly repoints nothing.
    const parameter = select.name;

    // Rewritten rather than parsed by hand: the value is a route value in a query string, and
    // building URLs by string surgery is how a file name with an ampersand in it becomes two
    // parameters. Put back as a path, not as the absolute URL the parser hands over: these came out
    // of the markup relative, and a rendered origin is a thing to get wrong later for no gain.
    /**
     * @param {string} url
     * @param {string} value
     */
    function repoint(url, value) {
        const parsed = new URL(url, window.location.href);

        parsed.searchParams.set(parameter, value);

        return parsed.pathname + parsed.search;
    }

    /** @param {string} value */
    function retarget(value) {
        /** @type {NodeListOf<HTMLFormElement>} */
        const targets = document.querySelectorAll("form[data-printer-target]");

        targets.forEach(function (target) {
            target.action = repoint(target.action, value);

            // A second submit on the same form emits its own formaction, which overrides the form's -
            // so the buttons carry their own copy of the printer and each needs repointing too.
            target.querySelectorAll("[formaction]").forEach(function (button) {
                button.setAttribute("formaction", repoint(/** @type {string} */ (button.getAttribute("formaction")), value));
            });
        });
    }

    const submit = function () {
        if (form.requestSubmit) {
            form.requestSubmit();
        } else {
            form.submit();
        }
    };

    select.addEventListener("change", function () {
        if (parameter && select.value) {
            retarget(select.value);
        }

        submit();
    });

    // The "only files this printer can print" filter travels in the same form, and once Save is
    // hidden a tick that waited for it would do nothing. It aims nothing at a printer, so there is
    // nothing to repoint first.
    form.querySelectorAll("input[type=checkbox]").forEach(function (box) {
        box.addEventListener("change", submit);
    });
})();

// Start client-side validation, which aspnet-client-validation does not do for itself. Its
// predecessor, jquery.validate.unobtrusive, started on its own - so this call is the entire
// behavioural difference between the two libraries as this application uses them.
//
// Deferred to DOMContentLoaded for two reasons that both matter. _ValidationScriptsPartial renders
// into the Scripts section, which _Layout places *after* this file, so aspnetValidation does not
// exist yet while this line is being read. And the library needs the form in the document to attach
// to it at all.
//
// Guarded because most pages render no form and therefore never load the library. An absent
// validator is the normal case here, not a failure.
//
// If this never runs, validation falls back to the server, which was always the thing that decides:
// the page posts, is rejected, and comes back with the same messages rendered by the same tag
// helpers. The cost of failure is a round trip, not an accepted bad value.
/* global aspnetValidation -- aspnet-client-validation's, from _ValidationScriptsPartial */
document.addEventListener("DOMContentLoaded", function () {
    "use strict";

    if (typeof aspnetValidation === "undefined") {
        return;
    }

    const validation = new aspnetValidation.ValidationService();

    // watch:true so fields added after load are picked up. Nothing here does that today; it costs a
    // MutationObserver and removes a trap from whoever adds the first dynamic form.
    validation.bootstrap({ watch: true });
});

// Copy-to-clipboard for a value that exists to be pasted somewhere else - the print host address on
// a printer's page, which goes into a slicer's settings and nowhere else.
//
// The button is rendered unconditionally rather than revealed by this file. A control that appears
// only once script has run is a worse experience for everyone in exchange for tidiness towards
// nobody: the fallback below means the button does something useful even where the clipboard API is
// missing, which is not a hypothetical - navigator.clipboard is undefined outside a secure context,
// and a deployment reached over plain HTTP on anything but localhost is exactly that.
// A read-only field that selects its whole contents on click, so a snippet can be copied with one
// keystroke. An attribute rather than an onclick, because the script policy admits no inline
// handlers: everything that runs on a page comes from a file, and this is where that one lives.
(function () {
    "use strict";

    const fields = document.querySelectorAll("[data-select-on-click]");

    Array.prototype.forEach.call(fields, function (/** @type {HTMLInputElement | HTMLTextAreaElement} */ field) {
        field.addEventListener("click", function () {
            field.select();
        });
    });
})();

// A copy button beside a read-only field. What it says comes from the group's data-label-*
// attributes, so it speaks the page's language rather than this file's.
(function () {
    "use strict";

    const groups = document.querySelectorAll("[data-copy]");

    if (!groups.length) {
        return;
    }

    /**
     * @typedef {HTMLElement & {
     *     dataset: { labelCopied: string, labelCopiedStatus: string, labelSelected: string, labelSelectedMac: string }
     * }} CopyGroup
     */
    Array.prototype.forEach.call(groups, function (/** @type {CopyGroup} */ group) {
        /** @type {HTMLInputElement | null} */
        const source = group.querySelector("[data-copy-source]");
        const button = group.querySelector("[data-copy-button]");

        if (!source || !button) {
            return;
        }

        // The status line lives outside the group so the layout does not move when it fills.
        const status = /** @type {ParentNode} */ (group.parentNode).querySelector("[data-copy-status]");
        const original = button.textContent;
        /** @type {number | undefined} */
        let revert;

        /**
         * @param {string} message
         * @param {boolean} copied
         */
        const say = function (message, copied) {
            button.textContent = copied ? group.dataset.labelCopied : original;

            if (status) {
                status.textContent = message;
            }

            window.clearTimeout(revert);

            revert = window.setTimeout(function () {
                button.textContent = original;

                if (status) {
                    status.textContent = "";
                }
            }, 2000);
        };

        // The keyboard fallback names one key, not both: a Mac copies with Cmd and everything else
        // with Ctrl. Operating-system family is one thing user-agent reduction left in place - it froze
        // the version, not the platform. A browser that disguises its platform gets the other key, and
        // an iPad asking for desktop sites reads as a Mac, which with a keyboard it behaves like.
        function selectedMessage() {
            const hints = navigator.userAgentData;
            const mac = hints && hints.platform ?
                hints.platform === "macOS" :
                /^Mac/.test(navigator.platform || "");

            return mac ? group.dataset.labelSelectedMac : group.dataset.labelSelected;
        }

        // Selecting first is not decoration: it is the fallback. Where the clipboard API is absent
        // the text is left selected and ready for the keyboard, so the button still advances the
        // user rather than failing silently.
        const select = function () {
            source.focus();
            source.setSelectionRange(0, source.value.length);
        };

        button.addEventListener("click", function () {
            select();

            if (!navigator.clipboard) {
                say(selectedMessage(), false);

                return;
            }

            navigator.clipboard.writeText(source.value).then(
                function () {
                    say(group.dataset.labelCopiedStatus, true);
                },
                function () {
                    // Permission refused, or a browser that has the API and will not use it here.
                    say(selectedMessage(), false);
                });
        });

        // Clicking the field itself selects the whole address, which is what anyone reaching for it
        // is about to do by hand.
        source.addEventListener("focus", select);
    });
}());
