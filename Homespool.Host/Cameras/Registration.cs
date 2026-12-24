using System;
using System.Net.Http.Headers;
using System.Text;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Homespool.Host.Http;

namespace Homespool.Host.Cameras;

/// <summary>
/// Wires up cameras, so <c>Program.cs</c> says what is being added rather than how.
/// </summary>
/// <remarks>
/// <c>Authorisation/Builder.cs</c> is the same idea for authorisation policies: the configuration
/// for a thing lives beside the thing.
/// </remarks>
public static class Registration
{
    /// <summary>
    /// Adds camera options, the stream-server client, the frame cache and the startup reconciler.
    /// </summary>
    public static IServiceCollection AddCameras(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<CameraOptions>()
                .Bind(configuration.GetSection(CameraOptions.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

        // Both clients reach only the sidecar, on the Compose network. There is deliberately no
        // address policy on the handler any more: since Homespool stopped fetching camera sources
        // itself, the only address these connect to is one the operator configured, and the check that
        // matters moved to CameraSourcePolicy - which runs before a source is handed over.
        //
        // The credential is applied here rather than at each call site, so no request can be written
        // that forgets it - the same reasoning that keeps the permission check inside the services.
        services.AddHttpClient(CameraSnapshotFetcher.HttpClientName).ConfigureHttpClient(ApplyCredential);
        services.AddHttpClient(Go2RtcClient.HttpClientName).ConfigureHttpClient(ApplyCredential);

        services.AddSingleton<ICameraSnapshotFetcher, CameraSnapshotFetcher>();
        services.AddSingleton<Go2RtcClient>();

        // Singleton because it is the cache: the frames it holds are the whole point, and a scoped
        // one would hold nothing between two requests of the same page.
        services.AddSingleton<CameraFrameCache>();

        // Reads the platform on every call, so there is nothing per request about it.
        services.AddSingleton<ILocalMachine, PlatformLocalMachine>();

        // Every dependency is a singleton and it holds no state of its own.
        services.AddSingleton<CameraSourcePolicy>();

        // Reads a bind-mounted directory; nothing per-request about it.
        services.AddSingleton<LocalCameraDevices>();

        // Singleton for its cache: the point of it is that a name is looked up once per camera and
        // not once per page render.
        services.AddSingleton<UsbDeviceNames>();

        // The one answer to "what is this camera called", so pages and endpoints cannot disagree.
        services.AddSingleton<CameraCredentialProtector>();

        services.AddSingleton<CameraDisplayNames>();

        // How each camera can be watched live: probed codecs, remembered for the life of the
        // process, plus the WebRTC address worked out at startup. Singleton because it is those
        // answers, and a scoped one would forget them between requests.
        services.AddSingleton<CameraLiveAvailability>();

        // The codec question is asked of the sidecar, so its answerer is the sidecar's chokepoint.
        services.AddSingleton<ICameraCodecProbe>(provider => provider.GetRequiredService<Go2RtcClient>());

        // Opens the live MJPEG stream and proves a frame arrived before the endpoint answers.
        services.AddSingleton<CameraStreamRelay>();

        // Singleton because it is the count of what is open across every request.
        services.AddSingleton<MjpegStreamLimiter>();

        // Singleton because it remembers each account's recent offers across requests.
        services.AddSingleton<WebRtcOfferLimiter>();

        // The one writer of camera streams to the sidecar. Singleton because it holds the per-camera
        // gates, and a gate only serialises the callers that share it.
        services.AddSingleton<CameraStreamSync>();

        // Writes the sidecar's WebRTC configuration. Singleton because it holds nothing per request
        // and both its callers - startup, and WebRtcStunApplier - want the same one.
        services.AddSingleton<WebRtcSidecarWriter>();

        // Scoped: holds a DbContext.

        // Scoped: all three hold a DbContext, and the access gate memoises within a request.
        services.AddScoped<Authorisation.CameraAccessService>();
        services.AddScoped<CameraService>();
        services.AddScoped<CameraStreamSweeper>();

        // Ordered, and the order is the design rather than the sequence they were written in.
        // Writing the WebRTC address is a read-modify-write of the sidecar's configuration file that
        // does not take the lock a stream registration takes, so a stream the reconciler registered
        // during it could be dropped from the file and lost at the restart that follows. The
        // configurer does not wait for that restart to finish, so the reconciler can still find the
        // sidecar restarting, and asks again until it answers.
        // IHostedService.StartAsync is awaited in registration order, which is why the configurer is
        // one; two BackgroundServices would start together on .NET 10 and race.
        services.AddHostedService<WebRtcConfigurer>();

        // Runs once at startup, after MigrateHomespoolData has made the tables exist. A singleton as
        // well as a hosted service, because WebRtcStunApplier runs the same pass after it restarts
        // the sidecar.
        services.AddSingleton<CameraStreamReconciler>();
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<CameraStreamReconciler>());

        // Puts a changed STUN choice into the sidecar while the application runs. Last, so that at
        // startup it finds whatever the configurer managed and only acts on what is still owed.
        services.AddHostedService<WebRtcStunApplier>();

        return services;
    }

    /// <summary>
    /// Puts the stream server's credential on a client, if one is configured.
    /// </summary>
    /// <remarks>
    /// Silently does nothing when either half is empty, which is the unauthenticated arrangement a
    /// deployment that never published the sidecar's port already had. Sending half a credential
    /// would fail every request for a reason nobody could see.
    /// </remarks>
    private static void ApplyCredential(IServiceProvider serviceProvider, System.Net.Http.HttpClient client)
    {
        CameraOptions options = serviceProvider.GetRequiredService<IOptionsMonitor<CameraOptions>>().CurrentValue;

        // Not a silent skip any more: Go2RtcClient refuses every call when this is false, so a client
        // without the header is never actually used. Returning early keeps this from inventing a
        // half-credential out of one configured half - see CameraOptions.IsAuthenticated.
        if (!options.IsAuthenticated)
        {
            return;
        }

        string pair = $"{options.ApiUsername}:{options.ApiPassword}";

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            AuthorizationSchemes.Basic, Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
    }
}
