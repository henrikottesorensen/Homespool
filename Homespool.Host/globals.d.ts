// What the page scripts find on window that the browser's own types do not describe. Declarations only,
// read by the type check and never served.

interface Window {
    /** Set by camera.js, for views that arrive after the page has loaded. */
    homespoolCameras?: {
        attachWithin(root: ParentNode): void;
    };

    /** From bootstrap.bundle.js. Only the parts the scripts use. */
    bootstrap?: {
        Alert: {
            getOrCreateInstance(element: Element): { close(): void };
        };
        Modal: new (element: Element) => { show(): void; hide(): void };
    };
}

interface Navigator {
    /** Chromium only. */
    readonly userAgentData?: { readonly platform: string };
}

/** aspnet-client-validation's, on the pages that render _ValidationScriptsPartial. */
declare const aspnetValidation: typeof import("aspnet-client-validation") | undefined;
