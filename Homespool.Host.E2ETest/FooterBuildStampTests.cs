using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Extensions.DependencyInjection;

using Homespool.Host.Accounts;
using Homespool.Model.Entities;

namespace Homespool.Host.E2ETest;

/// <summary>
/// The build stamp in the footer, and the one thing about it that is a decision rather than a layout
/// choice: it is shown to signed-in users only.
/// </summary>
/// <remarks>
/// <para>
/// <b>The anonymous case is the test that matters.</b> The shared layout renders on the sign-in and
/// registration pages, so an unguarded stamp would put the exact commit of the running deployment on
/// a public page - which names precisely which known defects apply, under the standing assumption
/// that the deployment is internet-facing. The guard is one
/// <c>@@if</c> in a shared file, which is exactly the kind of thing a later edit removes without
/// noticing, and nothing else in the suite would go red.
/// </para>
/// <para>
/// The unit tests beside this one cover what the stamp <i>says</i>; this covers only who can see it,
/// which is the half that cannot be checked without rendering a page as two different callers.
/// </para>
/// </remarks>
public sealed class FooterBuildStampTests : IAsyncLifetime
{
    private readonly ScratchDirectory _scratch = ScratchDirectory.Create("footer");
    private HomespoolFactory _factory = null!;

    public ValueTask InitializeAsync()
    {
        _factory = new HomespoolFactory(_scratch);

        _ = _factory.Server;

        using IServiceScope scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<SetupState>().MarkComplete();

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ASignedInPageCarriesTheBuildStampAndAnAnonymousOneDoesNot()
    {
        // Guards the two assertions below against passing vacuously. Both reduce to "the page does
        // not contain an empty string" if this process carries no stamp, which would look like a
        // clean pass while checking nothing at all.
        string stamp = BuildInformation.Summary;
        stamp.Should().NotBeNullOrWhiteSpace(
            "the assertions below cannot tell the two cases apart without a stamp to look for");

        using HttpClient anonymous = _factory.CreateClient();
        string anonymousBody = await anonymous.GetStringAsync("/Account/Login", TestContext.Current.CancellationToken);

        (HSUser _, HttpClient signedIn) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(
            _factory, "footer@example.com");

        using (signedIn)
        {
            string signedInBody = await signedIn.GetStringAsync("/", TestContext.Current.CancellationToken);

            signedInBody.Should().Contain(stamp);
            anonymousBody.Should().NotContain(stamp);
        }
    }

    /// <summary>
    /// The mark beside the stamp leads to the accounts screen.
    /// </summary>
    /// <remarks>
    /// A page name that matches no page is not an error: the tag helper renders an empty href, which
    /// looks like a link and reloads the page it is on. Only the rendered address can tell the two apart.
    /// </remarks>
    [Fact]
    public async Task TheAdminMarkLeadsToTheAccountsScreen()
    {
        (HSUser _, HttpClient signedIn) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(
            _factory, "footer-mark@example.com");

        using (signedIn)
        {
            string body = await signedIn.GetStringAsync("/", TestContext.Current.CancellationToken);

            Match mark = Regex.Match(body, "<a [^>]*footer-admin-mark[^>]*>");

            mark.Success.Should().BeTrue("a signed-in page carries the mark");
            mark.Value.Should().Contain("href=\"/Admin/Users\"");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();

        _factory?.Dispose();

        _scratch.Dispose();
    }
}
