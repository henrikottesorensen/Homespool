using System;
using System.Collections.Generic;

using AwesomeAssertions;

using Microsoft.Extensions.Time.Testing;

using Homespool.Host.PrusaConnect;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="PrinterFloodTimeouts"/>: each close doubles that printer's next timeout, up to a limit,
/// until a day passes without one.
/// </summary>
public class PrinterFloodTimeoutsTests
{
    private static readonly TimeSpan Configured = TimeSpan.FromSeconds(120);

    private readonly FakeTimeProvider _clock = new();
    private readonly PrinterFloodTimeouts _timeouts;

    public PrinterFloodTimeoutsTests()
    {
        _timeouts = new PrinterFloodTimeouts(_clock);
    }

    [Fact]
    public void EachCloseDoublesTheNextTimeoutUpToAnHour()
    {
        // Act
        List<double> seconds = [];

        for (int i = 0; i < 7; i++)
        {
            seconds.Add(_timeouts.For(7, Configured).TotalSeconds);
            _timeouts.Closed(7);
        }

        // Assert
        seconds.Should().Equal(120, 240, 480, 960, 1920, 3600, 3600);
    }

    [Fact]
    public void TheTimeoutStaysAtItsLimitHoweverManyCloses()
    {
        // Act
        for (int i = 0; i < 5000; i++)
        {
            _timeouts.Closed(7);
        }

        // Assert
        _timeouts.For(7, Configured).Should().Be(PrinterFloodTimeouts.Longest);
    }

    [Fact]
    public void AConfiguredTimeoutLongerThanTheLimitIsNotShortened()
    {
        // Arrange
        _timeouts.Closed(7);

        // Act
        TimeSpan timeout = _timeouts.For(7, TimeSpan.FromHours(3));

        // Assert
        timeout.Should().Be(TimeSpan.FromHours(3));
    }

    [Fact]
    public void OnePrintersClosesDoNotTouchAnothers()
    {
        // Act
        _timeouts.Closed(7);

        // Assert
        _timeouts.For(8, Configured).Should().Be(Configured);
    }

    /// <summary>Zero means never close, and a printer closed before it was set must not bring the close back.</summary>
    [Fact]
    public void ADisabledTimeoutStaysDisabledAfterACloseToo()
    {
        // Arrange
        _timeouts.Closed(7);

        // Act
        TimeSpan timeout = _timeouts.For(7, TimeSpan.Zero);

        // Assert
        timeout.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void ADayWithoutACloseStartsThePrinterOver()
    {
        // Arrange
        _timeouts.Closed(7);
        _timeouts.Closed(7);

        // Act, and assert as the day passes
        _clock.Advance(PrinterFloodTimeouts.ForgottenAfter - TimeSpan.FromSeconds(1));
        _timeouts.For(7, Configured).Should().Be(Configured * 4);

        _clock.Advance(TimeSpan.FromSeconds(1));
        _timeouts.For(7, Configured).Should().Be(Configured);

        _timeouts.Closed(7);
        _timeouts.For(7, Configured).Should().Be(Configured * 2, "the closes before are not counted again");
    }

    /// <summary>The time of day being corrected is not a day going by.</summary>
    [Fact]
    public void SettingTheClockForwardForgetsNothing()
    {
        // Arrange
        SettableTimeOfDay clock = new();
        PrinterFloodTimeouts timeouts = new(clock);
        timeouts.Closed(7);

        // Act
        clock.Correction = TimeSpan.FromDays(30);

        // Assert
        timeouts.For(7, Configured).Should().Be(Configured * 2);
    }

    /// <summary>
    /// A clock whose time of day can jump on its own, as a real one's does when it is corrected.
    /// <see cref="FakeTimeProvider"/> takes its timestamps from the time of day, so they are kept apart
    /// here.
    /// </summary>
    private sealed class SettableTimeOfDay : FakeTimeProvider
    {
        public TimeSpan Correction { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            return base.GetUtcNow() + Correction;
        }

        public override long GetTimestamp()
        {
            return base.GetUtcNow().Ticks;
        }
    }
}
