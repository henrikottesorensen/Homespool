using System;
using System.Linq;
using System.Reflection;

using AwesomeAssertions;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;

using Homespool.Host.Cameras;
using Homespool.Host.Controllers;

namespace Homespool.Host.Test;

/// <summary>
/// What bounds a WebRTC offer before the stream server is asked to answer it: how many an account may
/// make in a window, and how large one may be.
/// </summary>
public class WebRtcOfferLimiterTests
{
    private const long Alice = 1;
    private const long Bob = 2;

    private readonly SettableClock _clock = new();
    private readonly WebRtcOfferLimiter _limiter;

    public WebRtcOfferLimiterTests()
    {
        _limiter = new WebRtcOfferLimiter(_clock);
    }

    [Fact]
    public void AnAccountMayOfferUpToTheLimitAndNoMore()
    {
        Spend(Alice).Should().AllBeEquivalentTo(true);

        _limiter.TryAcquire(Alice).Should().BeFalse("this is one past the limit");
    }

    /// <summary>
    /// The reason the limit is per account: one account at its limit must not close live view for
    /// anybody else.
    /// </summary>
    [Fact]
    public void OneAccountsOffersAreNotAnothers()
    {
        Spend(Alice);

        _limiter.TryAcquire(Bob).Should().BeTrue();
    }

    /// <summary>
    /// Each offer frees its place a window after it was made, so no stretch of a window's length ever
    /// holds more than the limit - which a window on the clock's minute would allow twice over.
    /// </summary>
    [Fact]
    public void AnOfferFreesItsPlaceAWindowAfterItWasMade()
    {
        _limiter.TryAcquire(Alice);
        _clock.Advance(WebRtcOfferLimiter.Window / 2);

        for (int i = 1; i < WebRtcOfferLimiter.PermitLimit; i += 1)
        {
            _limiter.TryAcquire(Alice).Should().BeTrue();
        }

        _clock.Advance((WebRtcOfferLimiter.Window / 2) - TimeSpan.FromTicks(1));
        _limiter.TryAcquire(Alice).Should().BeFalse("the first offer is still inside the window");

        _clock.Advance(TimeSpan.FromTicks(1));
        _limiter.TryAcquire(Alice).Should().BeTrue("the first offer has left it");
        _limiter.TryAcquire(Alice).Should().BeFalse("the others have not");
    }

    /// <summary>
    /// A page that keeps trying while it is refused is let in as soon as one that waited would be.
    /// </summary>
    [Fact]
    public void ARefusedOfferIsNotCounted()
    {
        Spend(Alice);

        for (int i = 0; i < 5; i += 1)
        {
            _clock.Advance(WebRtcOfferLimiter.Window / 6);
            _limiter.TryAcquire(Alice).Should().BeFalse();
        }

        _clock.Advance(WebRtcOfferLimiter.Window / 6);

        Spend(Alice).Should().AllBeEquivalentTo(true);
    }

    [Fact]
    public void AnAccountThatStoppedOfferingIsForgotten()
    {
        _limiter.TryAcquire(Alice);
        _clock.Advance(WebRtcOfferLimiter.Window);

        _limiter.TryAcquire(Bob);

        _limiter.Accounts.Should().Be(1, "only Bob has offered within the window");
    }

    /// <summary>
    /// The clock being set back, as a time server does to a board that woke up wrong, does not keep an
    /// account waiting any longer.
    /// </summary>
    [Fact]
    public void SettingTheClockBackDoesNotLengthenTheWait()
    {
        Spend(Alice);

        _clock.SetBack = TimeSpan.FromHours(1);
        _clock.Advance(WebRtcOfferLimiter.Window);

        _limiter.TryAcquire(Alice).Should().BeTrue("a window has passed, whatever the time of day says");
    }

    /// <summary>
    /// The endpoint caps the request body, which is what bounds the session description in it.
    /// </summary>
    /// <remarks>
    /// Read rather than exercised: <c>RequestSizeLimitAttribute</c> acts through a feature Kestrel has
    /// and <c>TestServer</c> does not, so an in-memory host reads past the cap. What can regress here is
    /// the attribute going missing or its number drifting.
    /// </remarks>
    [Fact]
    public void AnOffersBodyIsCapped()
    {
        CustomAttributeData? cap = typeof(CameraController).GetMethod(nameof(CameraController.WebRtc))!
                                                           .GetCustomAttributesData()
                                                           .SingleOrDefault(a => a.AttributeType == typeof(RequestSizeLimitAttribute));

        cap.Should().NotBeNull("an offer is read whole, and nothing else bounds how large it may be");
        cap!.ConstructorArguments.Single().Value.Should().Be(64L * 1024, "browsers send four to seven kilobytes");
    }

    private bool[] Spend(long userId)
    {
        return [.. Enumerable.Range(0, WebRtcOfferLimiter.PermitLimit).Select(_ => _limiter.TryAcquire(userId))];
    }

    /// <summary>A clock whose time of day can be set back while its timestamps go on, as a real one's do.</summary>
    private sealed class SettableClock : FakeTimeProvider
    {
        public TimeSpan SetBack { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            return base.GetUtcNow() - SetBack;
        }

        /// <summary>From the clock as it was never set back; the base class reads the time of day above.</summary>
        public override long GetTimestamp()
        {
            return base.GetUtcNow().Ticks;
        }
    }
}
