using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Playwright;

using static Microsoft.Playwright.Assertions;

namespace Homespool.Host.BrowserTest;

/// <summary>
/// Dropping a file onto a printer's firmware page - <c>site.js</c>'s upload zone, held to one image
/// per drop.
/// </summary>
/// <remarks>
/// <para>
/// <b>The drop is dispatched, not dragged</b>: a drag from the desktop is outside what a browser
/// automation can do, so the test builds the <c>DataTransfer</c> a real drop would carry and fires the
/// <c>drop</c> event at the zone with it. Everything after that - the post, the reload, the server's
/// answer - is the page's own.
/// </para>
/// <para>
/// <b>The dropped bytes are not firmware</b>, so the test needs no Prusa image and runs wherever the
/// suite does. The store's refusal is the proof the file reached it: the sentence names what was
/// dropped, and only the server writes it.
/// </para>
/// </remarks>
public sealed class FirmwareDropTests(Browsers browsers)
{
    /// <summary>
    /// One file dropped is posted to the page's upload handler at once, and the page comes back with
    /// the store's answer about it.
    /// </summary>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task OneDroppedFileIsUploadedAndAnswered(string engine)
    {
        await using CameraHost host = await CameraHost.StartAsync($"browser-firmware-drop-{engine}");
        await using IBrowserContext context = await OpenAsync(host, engine, "firmware-drop-one");
        IPage page = context.Pages[0];

        await DropAsync(page, "firmware.bbf");

        await Expect(page.Locator(".alert-danger"))
            .ToContainTextAsync("firmware.bbf’ is not a firmware image Homespool can read");
        await Expect(page.Locator("[data-upload-dropzone]")).ToBeVisibleAsync();
    }

    /// <summary>
    /// Two files dropped are refused in the browser with the page's own sentence, and nothing is posted.
    /// </summary>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task TwoDroppedFilesAreRefusedWithoutPosting(string engine)
    {
        await using CameraHost host = await CameraHost.StartAsync($"browser-firmware-drop-two-{engine}");
        await using IBrowserContext context = await OpenAsync(host, engine, "firmware-drop-two");
        IPage page = context.Pages[0];

        TaskCompletionSource<IDialog> said = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int posts = 0;

        page.Dialog += (_, dialog) => said.TrySetResult(dialog);
        page.Request += (_, request) =>
        {
            if (request.Method == "POST")
            {
                Interlocked.Increment(ref posts);
            }
        };

        // The alert holds the drop's handler, and so the dispatch, until it is answered - so the drop is
        // left running while the dialog is read and accepted.
        Task drop = DropAsync(page, "core-one.bbf", "mk4.bbf");
        IDialog dialog = await said.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        string message = dialog.Message;
        await dialog.AcceptAsync();
        await drop;

        message.Should().Be("Drop one firmware image at a time - 2 were dropped.");
        Volatile.Read(ref posts).Should().Be(0, "a refused drop sends nothing");
        await Expect(page.Locator(".alert")).ToHaveCountAsync(0);
    }

    /// <summary>
    /// Fires a drop at the upload zone carrying files of these names, each holding a few bytes that are
    /// not firmware.
    /// </summary>
    private static async Task DropAsync(IPage page, params string[] names)
    {
        await using IJSHandle transfer = await page.EvaluateHandleAsync(
            """
            names => {
                const transfer = new DataTransfer();
                for (const name of names) {
                    transfer.items.add(new File(["not firmware at all"], name));
                }
                return transfer;
            }
            """,
            names);

        await page.Locator("[data-upload-dropzone]")
                  .DispatchEventAsync("drop", new Dictionary<string, object> { ["dataTransfer"] = transfer });
    }

    /// <summary>
    /// Signs in as an account with a printer and opens that printer's firmware page - the context's one
    /// page.
    /// </summary>
    private async Task<IBrowserContext> OpenAsync(CameraHost host, string engine, string name)
    {
        string email = $"{name}@example.com";
        (HttpClient client, Guid printer) = await host.AccountWithPrinterAsync(email);
        client.Dispose();

        IBrowserContext context = await browsers.NewContextAsync(engine, host.BaseAddress);

        try
        {
            IPage page = await CameraHost.SignInAsync(context, email);

            await page.GotoAsync($"/Printers/Firmware/{printer}");
            await Expect(page.Locator("[data-upload-dropzone]")).ToBeVisibleAsync();

            return context;
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }
    }
}
