// Adding a passkey: ask the server for creation options, hand them to the browser's authenticator,
// and post what comes back. The registration half of what passkey-signin.js does for sign-in, with
// the same hand-written base64url in both directions - the two files share nothing on purpose, since
// a page loads one or the other and never both.
(function () {
    "use strict";

    // The form the page renders: where to ask, what to say, and the field the answer goes back in.
    /**
     * @typedef {HTMLFormElement & {
     *     dataset: { passkeyOptions: string, passkeyCancelled: string, passkeyAlreadyThere: string },
     *     elements: { credential: HTMLInputElement }
     * }} PasskeyForm
     */
    const form = /** @type {PasskeyForm | null} */ (document.getElementById("passkey-register-form"));
    const button = /** @type {HTMLButtonElement | null} */ (document.getElementById("passkey-add"));
    const error = document.getElementById("passkey-error");

    if (!form || !button || !error) {
        return;
    }

    if (!window.PublicKeyCredential || !navigator.credentials || !navigator.credentials.create) {
        return;
    }

    button.hidden = false;

    /** @param {string} text */
    function fromBase64Url(text) {
        const base64 = text.replace(/-/g, "+").replace(/_/g, "/");
        const padded = base64 + "===".slice((base64.length + 3) % 4);
        const binary = window.atob(padded);
        const bytes = new Uint8Array(binary.length);

        for (let i = 0; i < binary.length; i += 1) {
            bytes[i] = binary.charCodeAt(i);
        }

        return bytes.buffer;
    }

    /** @param {ArrayBuffer} buffer */
    function toBase64Url(buffer) {
        const bytes = new Uint8Array(buffer);
        let binary = "";

        for (let i = 0; i < bytes.length; i += 1) {
            binary += String.fromCharCode(bytes[i]);
        }

        return window.btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
    }

    // The algorithms an authenticator is asked for, in the order it is asked: COSE's ES512
    // (P-521), ES384 (P-384), PS384 and RS384 (RSA under SHA-384), RS256 (RSA under SHA-256), and
    // last ES256 (P-256). It takes the first it can do, so a security key that has a larger curve
    // uses it, one that has RSA and no larger curve uses that - Windows Hello among them, whose RSA
    // is RS256 alone - and everything else lands on P-256.
    //
    // THE ORDER IS DECIDED HERE, BECAUSE THE SERVER CANNOT. Which algorithms are allowed is the
    // server's rule - IdentityConfiguration.PasskeyAlgorithms, the same six - and it sends only
    // those. But the framework sends them in an order of its own, P-256 first, with nothing that
    // moves an entry, and it checks a new credential's algorithm against the set and not against
    // the order. So the order is the page's to choose. An algorithm the server did not send is
    // never added: it would make a passkey the server then refuses.
    //
    // docs/cryptography.md has why a 256-bit curve is the last resort and not simply gone.
    const OFFERED_ALGORITHMS = [-36, -35, -38, -258, -257, -7];

    /** @param {PublicKeyCredentialParameters[]} parameters */
    function offered(parameters) {
        return parameters.filter(function (parameter) {
            return OFFERED_ALGORITHMS.indexOf(parameter.alg) !== -1;
        }).sort(function (a, b) {
            return OFFERED_ALGORITHMS.indexOf(a.alg) - OFFERED_ALGORITHMS.indexOf(b.alg);
        });
    }

    // The creation options as the server sends them, with the binary fields decoded: what
    // PublicKeyCredential.parseCreationOptionsFromJSON does in browsers that have it - and
    // pubKeyCredParams narrowed and reordered, which it does not do.
    /** @param {PublicKeyCredentialCreationOptionsJSON} json */
    function toCreationOptions(json) {
        const options = {
            rp: json.rp,
            user: {
                id: fromBase64Url(json.user.id),
                name: json.user.name,
                displayName: json.user.displayName,
            },
            challenge: fromBase64Url(json.challenge),
            pubKeyCredParams: offered(json.pubKeyCredParams || []),
            timeout: json.timeout,
            /** @type {PublicKeyCredentialDescriptor[]} */
            excludeCredentials: [],
            authenticatorSelection: json.authenticatorSelection,
            attestation: /** @type {AttestationConveyancePreference | undefined} */ (json.attestation),
        };

        (json.excludeCredentials || []).forEach(function (descriptor) {
            options.excludeCredentials.push({
                type: /** @type {"public-key"} */ (descriptor.type),
                id: fromBase64Url(descriptor.id),
                transports: /** @type {AuthenticatorTransport[]} */ (descriptor.transports || []),
            });
        });

        return options;
    }

    // The credential as the server expects it: what credential.toJSON() returns.
    /** @param {PublicKeyCredential} credential */
    function toCredentialJson(credential) {
        const response = /** @type {AuthenticatorAttestationResponse} */ (credential.response);

        return JSON.stringify({
            id: credential.id,
            rawId: toBase64Url(credential.rawId),
            type: credential.type,
            authenticatorAttachment: credential.authenticatorAttachment || null,
            clientExtensionResults: credential.getClientExtensionResults ? credential.getClientExtensionResults() : {},
            response: {
                attestationObject: toBase64Url(response.attestationObject),
                clientDataJSON: toBase64Url(response.clientDataJSON),
                transports: response.getTransports ? response.getTransports() : [],
            },
        });
    }

    // Marks the server's refusal apart from everything the browser can reject with.
    /** @param {string} message */
    function refused(message) {
        const refusal = /** @type {Error & { refusal?: boolean }} */ (new Error(message));
        refusal.refusal = true;
        return refusal;
    }

    /** @param {string} message */
    const showError = function (message) {
        error.textContent = message;
        error.hidden = false;
        button.disabled = false;
    };

    // Listened for on the document, not on the form, so that one press starts one ceremony. The form
    // has a validated field, and the validation library holds a submit back at the form, validates, and
    // then sends a second one of its own. A listener on the form is called for both, whatever the name;
    // only the one that passed validation gets as far as the document. Two ceremonies fail rather than
    // merely repeat, because the second challenge's cookie replaces the first's. Without the library
    // the one submit there is arrives here just the same.
    document.addEventListener("submit", function (event) {
        if (event.target !== form) {
            return;
        }

        event.preventDefault();

        // A press while an earlier one is still being validated is not held back, so it gets here too.
        if (button.disabled) {
            return;
        }

        error.hidden = true;
        button.disabled = true;

        // Built from this form so the antiforgery field travels with the challenge request.
        const body = new FormData(form);

        fetch(form.dataset.passkeyOptions, { method: "POST", body: body, credentials: "same-origin" })
            .then(function (response) {
                if (response.status === 404) {
                    button.hidden = true;
                    throw new Error("withheld");
                }

                if (!response.ok) {
                    // A refusal that answers with a sentence to show is shown; anything else gets
                    // the generic one.
                    return response.json().then(function (refusal) {
                        throw refused(refusal && refusal.message ? refusal.message : "");
                    }, function () {
                        throw refused("");
                    });
                }

                return response.json();
            })
            .then(function (json) {
                return navigator.credentials.create({ publicKey: toCreationOptions(json) });
            })
            .then(function (credential) {
                if (!credential) {
                    throw new DOMException("No credential", "NotAllowedError");
                }

                form.elements.credential.value = toCredentialJson(/** @type {PublicKeyCredential} */ (credential));

                // A native submit from here on: the server answers with a redirect or the page with
                // its message.
                HTMLFormElement.prototype.submit.call(form);
            })
            .catch(function (reason) {
                if (reason && reason.message === "withheld") {
                    return;
                }

                // Only the server's sentence is shown as it came: it is in the page's language. What
                // the browser rejects with is in the browser's words, not the page's - and this file's
                // own "No credential" was English on every page - so none of it is shown.
                // InvalidStateError is "this authenticator already holds a passkey for this account",
                // which the exclude list asks it to say; NotAllowedError, and anything else, is
                // cancelled or timed out.
                if (reason && reason.refusal && reason.message) {
                    showError(reason.message);
                } else if (reason && reason.name === "InvalidStateError") {
                    showError(form.dataset.passkeyAlreadyThere);
                } else {
                    showError(form.dataset.passkeyCancelled);
                }
            });
    });
})();
