using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.Transfers;

namespace Homespool.Host.Test;

/// <summary>
/// What <see cref="TransferOfferStore"/> promises about who may open an offer and when it leaves
/// service - the binding to a printer, the release a printer's own terminal event triggers, the
/// limits on an offer nobody came back for, on one that never ends and on how many may read one at
/// once, and the hook that lets a key kept beside an offer follow it out.
/// </summary>
public sealed class TransferOfferStoreTests : IDisposable
{
    private const int Printer = 7;
    private const int OtherPrinter = 8;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"hs-offers-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _clock = new();
    private readonly ChangeableMonitor<PrusaConnectOptions> _options = TestOptions.Monitor(new PrusaConnectOptions());
    private readonly TransferOfferStore _store;

    public TransferOfferStoreTests()
    {
        _store = new TransferOfferStore(_clock, _options, NullLogger<TransferOfferStore>.Instance);

        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>
    /// A release names the offer and the printer, and both have to match: the printer the offer was
    /// made to cannot give back somebody else's, and a stranger cannot give back this one.
    /// </summary>
    [Fact]
    public void AReleaseByHashRetiresOnlyAnOfferBoundToThatPrinter()
    {
        // Arrange
        string token = Offer(Printer);

        // Act
        _store.Release(OtherPrinter, token);

        // Assert
        _store.TryOpen(token, Printer, out ITransferContent? stillThere).Should().BeTrue("another printer's release must not touch it");
        stillThere!.Dispose();

        // Act
        _store.Release(Printer, token);

        // Assert
        _store.TryOpen(token, Printer, out _).Should().BeFalse("the printer it was made to has said the transfer is over");
    }

    /// <summary>
    /// The actor never learns the token on the encrypted and raw-fetch paths, so a release without
    /// one retires everything idle for that printer - and nothing for any other.
    /// </summary>
    [Fact]
    public void AReleaseWithoutAHashRetiresEveryIdleOfferForThatPrinterAlone()
    {
        // Arrange
        string first = Offer(Printer);
        string second = Offer(Printer);
        string foreign = Offer(OtherPrinter);

        // Act
        _store.Release(Printer, hash: null);

        // Assert
        _store.TryOpen(first, Printer, out _).Should().BeFalse();
        _store.TryOpen(second, Printer, out _).Should().BeFalse("a timed-out send's leftover goes with it");

        _store.TryOpen(foreign, OtherPrinter, out ITransferContent? untouched).Should().BeTrue("the other printer's offer is not this printer's to release");
        untouched!.Dispose();
    }

    /// <summary>
    /// A release without a hash must not cut a fetch that is in progress. The encrypted download is
    /// served as separate range requests, and the printer's transfer slot is shared with other
    /// uploads, so "idle" is what stands between a stray terminal event and a truncated file.
    /// </summary>
    [Fact]
    public void AReleaseWithoutAHashLeavesAnOfferSomebodyIsReading()
    {
        // Arrange
        string token = Offer(Printer);
        _store.TryOpen(token, Printer, out ITransferContent? reading).Should().BeTrue();

        // Act
        _store.Release(Printer, hash: null);

        // Assert
        _store.TryOpen(token, Printer, out ITransferContent? again).Should().BeTrue("a borrowed offer is not idle");
        again!.Dispose();
        reading!.Dispose();
    }

    /// <summary>
    /// <b>Revoking a printer's offers takes one being read as well</b>, which is what separates it
    /// from a release: the printer is gone, so nothing it fetches next should open. The read under way
    /// keeps its handle until it gives it back, and no other printer's offer moves.
    /// </summary>
    [Fact]
    public async Task RevokeAllTakesEveryOfferForThatPrinterEvenOneBeingRead()
    {
        // Arrange
        List<string> retired = [];
        _store.Retired += retired.Add;

        string idle = Offer(Printer);
        string borrowed = Offer(Printer);
        string foreign = Offer(OtherPrinter);
        _store.TryOpen(borrowed, Printer, out ITransferContent? reading).Should().BeTrue();

        // Act
        _store.RevokeAll(Printer);

        // Assert
        _store.TryOpen(idle, Printer, out _).Should().BeFalse();
        _store.TryOpen(borrowed, Printer, out _).Should().BeFalse("a borrowed offer goes too, unlike a release");
        retired.Should().BeEquivalentTo([idle, borrowed], "the hook is what zeroes a key kept beside each offer");

        byte[] buffer = new byte[16];
        (await reading!.ReadAsync(buffer, 0, TestContext.Current.CancellationToken)).Should().Be(16, "the read under way keeps its handle");
        reading.Dispose();

        _store.TryOpen(foreign, OtherPrinter, out ITransferContent? untouched).Should().BeTrue("another printer's offer is not part of it");
        untouched!.Dispose();
    }

    /// <summary>
    /// Every way out of the store raises the hook once with the token, so a key kept beside an offer
    /// can follow it: revoke, release, and a re-offer under the same token. The sweep has its own
    /// tests below.
    /// </summary>
    [Fact]
    public void EveryRetirementRaisesRetiredWithTheToken()
    {
        // Arrange
        List<string> retired = [];
        _store.Retired += retired.Add;

        string revoked = Offer(Printer);
        string released = Offer(Printer);
        string replaced = Offer(Printer);

        // Act
        _store.Revoke(revoked);
        _store.Release(Printer, released);
        _store.Offer(replaced, WriteFile(), Printer).Should().NotBeNull();

        // Assert
        retired.Should().Equal(revoked, released, replaced);
    }

    /// <summary>
    /// The key store follows the offer store out by construction: retiring the offer is what zeroes
    /// the key, whichever path retired it, so no caller has to remember two revokes.
    /// </summary>
    [Fact]
    public void RetiringAnOfferRevokesTheKeyRegisteredBesideIt()
    {
        // Arrange
        EncryptedTransferOffers keys = new(_store);
        string ivHex = Offer(Printer);
        keys.Register(ivHex, RandomNumberGenerator.GetBytes(TransferCipher.KeyLength), ivHex, Printer);
        keys.Find(ivHex).Should().NotBeNull();

        // Act
        _store.Release(Printer, hash: null);

        // Assert
        keys.Find(ivHex).Should().BeNull("a key that outlived its bytes would be a secret kept for nothing");
    }

    /// <summary>
    /// A fetch holds its key from the lookup until its body has been written, and a revoke in that
    /// time - a cancelled send, the printer refusing the command - must not change the key under it:
    /// zeroed, it would encrypt the file under key 0.
    /// </summary>
    [Fact]
    public void AKeyFoundBeforeARevokeIsNotZeroedByIt()
    {
        // Arrange
        EncryptedTransferOffers keys = new(_store);
        string ivHex = Offer(Printer);
        byte[] key = RandomNumberGenerator.GetBytes(TransferCipher.KeyLength);
        keys.Register(ivHex, key, ivHex, Printer);
        EncryptedTransfer found = keys.Find(ivHex)!;

        // Act
        _store.Revoke(ivHex);

        // Assert
        keys.Find(ivHex).Should().BeNull();
        found.Key.Should().Equal(key, "the request that found the key owns its own copy");
    }

    /// <summary>
    /// A printer fetches as soon as it has accepted the command, so an offer nobody has opened
    /// within minutes belongs to a printer that went away - and it takes its key with it.
    /// </summary>
    [Fact]
    public void ASweepClosesAnOfferNoPrinterEverOpened()
    {
        // Arrange
        EncryptedTransferOffers keys = new(_store);
        string ivHex = Offer(Printer);
        keys.Register(ivHex, RandomNumberGenerator.GetBytes(TransferCipher.KeyLength), ivHex, Printer);

        _clock.Advance(TransferOfferStore.CollectWithin);

        // Act
        _store.SweepIdle();

        // Assert
        keys.Find(ivHex).Should().BeNull("the sweep alone retired it, and the key goes when the bytes do");
    }

    [Fact]
    public void ASweepLeavesAnOfferStillInsideItsWindow()
    {
        // Arrange
        string token = Offer(Printer);

        _clock.Advance(TransferOfferStore.CollectWithin - TimeSpan.FromSeconds(1));

        // Act
        _store.SweepIdle();

        // Assert
        _store.TryOpen(token, Printer, out ITransferContent? content).Should().BeTrue();
        content!.Dispose();
    }

    /// <summary>
    /// Once a printer has opened an offer the longer limit applies, because firmware does come back:
    /// it retries a dropped download and resumes one across a reboot, under the same token.
    /// </summary>
    [Fact]
    public void AnOpenedOfferIsKeptLongerForThePrinterToComeBackTo()
    {
        // Arrange
        List<string> retired = [];
        _store.Retired += retired.Add;

        string token = Offer(Printer);
        _store.TryOpen(token, Printer, out ITransferContent? firstAttempt).Should().BeTrue();
        firstAttempt!.Dispose();

        // Act
        _clock.Advance(TransferOfferStore.ResumeWithin - TimeSpan.FromSeconds(1));
        _store.SweepIdle();

        // Assert
        retired.Should().BeEmpty("a dropped download may still resume");

        // Act
        _clock.Advance(TimeSpan.FromSeconds(1));
        _store.SweepIdle();

        // Assert
        retired.Should().Equal(token);
    }

    /// <summary>
    /// A download is several requests, and the offer is idle between any two of them. The wait for
    /// the printer to come back is counted from when it last let go, so a transfer that is merely
    /// long is not refused its next request for the offer's age.
    /// </summary>
    [Fact]
    public void TheWaitForAPrinterToComeBackStartsWhenItLastLetGo()
    {
        // Arrange
        string token = Offer(Printer);
        _store.TryOpen(token, Printer, out ITransferContent? firstRange).Should().BeTrue();

        // Thirty-five minutes of reading and twenty idle: older than the wait, idle for less than
        // it, and still inside the hour's ceiling.
        _clock.Advance(TransferOfferStore.ResumeWithin + TimeSpan.FromMinutes(5));
        firstRange!.Dispose();

        _clock.Advance(TransferOfferStore.ResumeWithin - TimeSpan.FromMinutes(10));
        _store.SweepIdle();

        // Act
        bool opened = _store.TryOpen(token, Printer, out ITransferContent? nextRange);

        // Assert
        opened.Should().BeTrue("the offer is older than the wait, but the printer let go of it less than that ago");
        nextRange!.Dispose();
    }

    /// <summary>
    /// A wait that restarts with every fetch never ends on its own, and on the encrypted path the
    /// token that restarts it travels in a plain-HTTP URL. The configured ceiling runs from when
    /// the offer was made and no fetch moves it.
    /// </summary>
    [Fact]
    public void AnOfferKeptAliveByFetchingStillEndsAtTheConfiguredCeiling()
    {
        // Arrange
        TimeSpan ceiling = _options.CurrentValue.TransferOfferMaxLifetime;
        TimeSpan step = TransferOfferStore.ResumeWithin - TimeSpan.FromMinutes(1);
        string token = Offer(Printer);

        _store.TryOpen(token, Printer, out ITransferContent? first).Should().BeTrue();
        first!.Dispose();

        // Act
        for (TimeSpan age = step; age < ceiling; age += step)
        {
            _clock.Advance(step);
            _store.TryOpen(token, Printer, out ITransferContent? fetch).Should().BeTrue("at {0} it is inside both limits", age);
            fetch!.Dispose();
        }

        _clock.Advance(step);

        // Assert
        _store.TryOpen(token, Printer, out _).Should().BeFalse("it was given back a moment ago, and is past the ceiling all the same");
    }

    /// <summary>
    /// The ceiling is read when it is applied, not when the offer was made, so raising it rescues
    /// a transfer already under way - which is the moment somebody goes looking for the setting.
    /// </summary>
    [Fact]
    public void RaisingTheCeilingAppliesToAnOfferAlreadyStanding()
    {
        // Arrange
        string token = Offer(Printer);
        _store.TryOpen(token, Printer, out ITransferContent? reading).Should().BeTrue();

        _clock.Advance(_options.CurrentValue.TransferOfferMaxLifetime + TimeSpan.FromMinutes(1));
        reading!.Dispose();

        // Act
        _options.Set(new PrusaConnectOptions { TransferOfferMaxLifetimeMinutes = 240 });

        // Assert
        _store.TryOpen(token, Printer, out ITransferContent? resumed).Should().BeTrue();
        resumed!.Dispose();
    }

    /// <summary>
    /// No limit bounds a request in progress. A borrowed offer is passed over however old it
    /// is, and collected by the first sweep after it is given back.
    /// </summary>
    [Fact]
    public void ASweepLeavesAnOfferSomebodyIsReadingUntilItIsGivenBack()
    {
        // Arrange
        List<string> retired = [];
        _store.Retired += retired.Add;

        string token = Offer(Printer);
        _store.TryOpen(token, Printer, out ITransferContent? reading).Should().BeTrue();

        _clock.Advance(_options.CurrentValue.TransferOfferMaxLifetime + TimeSpan.FromHours(1));

        // Act
        _store.SweepIdle();

        // Assert
        retired.Should().BeEmpty("a slow transfer is not an abandoned one");

        // Act
        reading!.Dispose();
        _store.SweepIdle();

        // Assert
        retired.Should().Equal(token);
    }

    /// <summary>
    /// A borrowed offer is never abandoned, so a ceiling checked only on idle offers is one that two
    /// overlapping fetches step around for ever. Each new fetch is refused at the ceiling however
    /// many are still reading.
    /// </summary>
    [Fact]
    public void OverlappingFetchesDoNotCarryAnOfferPastTheConfiguredCeiling()
    {
        // Arrange
        TimeSpan ceiling = _options.CurrentValue.TransferOfferMaxLifetime;
        TimeSpan step = TimeSpan.FromMinutes(1);
        string token = Offer(Printer);

        _store.TryOpen(token, Printer, out ITransferContent? held).Should().BeTrue();

        // Act - each fetch starts before the last one is given back, so somebody is always reading
        for (TimeSpan age = step; age < ceiling; age += step)
        {
            _clock.Advance(step);
            _store.TryOpen(token, Printer, out ITransferContent? next).Should().BeTrue("at {0} it is inside the ceiling", age);
            held!.Dispose();
            held = next;
        }

        _clock.Advance(step);

        // Assert
        _store.TryOpen(token, Printer, out _).Should().BeFalse("it is at the ceiling, and a fetch in progress does not move it");
        held!.Dispose();
    }

    /// <summary>
    /// The ceiling stops new readers, not the one already reading, and a transfer still reading is
    /// still standing - the queue would otherwise send the file again under it. The offer is closed
    /// by the first sweep after it is given back.
    /// </summary>
    [Fact]
    public async Task AReadInProgressAtTheCeilingKeepsReadingAndItsTransferStillStands()
    {
        // Arrange
        List<string> retired = [];
        _store.Retired += retired.Add;

        string token = Offer(Printer);
        _store.TryOpen(token, Printer, out ITransferContent? reading).Should().BeTrue();

        _clock.Advance(_options.CurrentValue.TransferOfferMaxLifetime);

        // Act
        bool reopened = _store.TryOpen(token, Printer, out _);
        int read = await reading!.ReadAsync(new byte[64], 0, TestContext.Current.CancellationToken);

        // Assert
        reopened.Should().BeFalse("no new reader starts past the ceiling");
        read.Should().Be(64, "the reader already in keeps its view");
        _store.HasStandingOffer(Printer).Should().BeTrue("the transfer is still reading");
        retired.Should().BeEmpty("a refused reader does not take the offer out from under the one reading it");

        // Act
        reading.Dispose();
        _store.SweepIdle();

        // Assert
        retired.Should().Equal(token);
    }

    /// <summary>
    /// Anyone who saw an encrypted download's URL can fetch it, and every fetch is a disk read and
    /// an AES pass. So one offer lends itself to at most <see cref="TransferOfferStore.MaxReaders"/>
    /// readers at once, and a view given back makes room for the next.
    /// </summary>
    [Fact]
    public void AnOfferLendsItselfToNoMoreThanItsReadersAtOnce()
    {
        // Arrange
        string token = Offer(Printer);
        List<ITransferContent> readers = [];

        for (int i = 0; i < TransferOfferStore.MaxReaders; i++)
        {
            _store.TryOpen(token, Printer, out ITransferContent? reader).Should().BeTrue("reader {0} is within the cap", i + 1);
            readers.Add(reader!);
        }

        // Act
        bool overCap = _store.TryOpen(token, Printer, out _);

        // Assert
        overCap.Should().BeFalse("the offer is already lent to as many readers as it allows");

        // Act
        readers[0].Dispose();

        // Assert
        _store.TryOpen(token, Printer, out ITransferContent? next).Should().BeTrue("one reader gave its view back");
        readers.Add(next!);

        foreach (ITransferContent reader in readers)
        {
            reader.Dispose();
        }
    }

    /// <summary>
    /// The limit is exact for whoever presents the token, whatever the sweep's timer is doing: an
    /// offer past it does not open, and is retired by the attempt.
    /// </summary>
    [Fact]
    public void AnOfferPastItsLimitDoesNotOpenEvenBeforeASweepReachesIt()
    {
        // Arrange
        List<string> retired = [];
        _store.Retired += retired.Add;

        string token = Offer(Printer);

        _clock.Advance(TransferOfferStore.CollectWithin);

        // Act
        bool opened = _store.TryOpen(token, Printer, out _);

        // Assert
        opened.Should().BeFalse();
        retired.Should().Equal(token);
    }

    /// <summary>
    /// Another printer presenting the token is refused before its age is looked at, so a stranger
    /// cannot retire an offer by asking for it.
    /// </summary>
    [Fact]
    public void AnotherPrinterAskingForAnExpiredOfferDoesNotRetireIt()
    {
        // Arrange
        List<string> retired = [];
        _store.Retired += retired.Add;

        string token = Offer(Printer);

        _clock.Advance(TransferOfferStore.CollectWithin);

        // Act
        bool opened = _store.TryOpen(token, OtherPrinter, out _);

        // Assert
        opened.Should().BeFalse();
        retired.Should().BeEmpty();
    }

    /// <summary>
    /// The list a restart warning is built on names each standing transfer once, by printer and file,
    /// and leaves out what has already ended: a released offer, and one past its limit that no sweep
    /// has reached yet.
    /// </summary>
    [Fact]
    public void StandingOffersNameEachTransferOnceAndOnlyWhileItStands()
    {
        // Arrange
        string file = WriteFile();
        string otherFile = WriteFile();
        string resent = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        Offer(Printer, file);
        _store.Offer(resent, file, Printer).Should().NotBeNull();
        string other = Offer(OtherPrinter, otherFile);

        // Act, Assert
        _store.StandingOffers().Should().BeEquivalentTo(
            [(Printer, Path.GetFileName(file)), (OtherPrinter, Path.GetFileName(otherFile))],
            "a resend of the same file to the same printer is one transfer to whoever reads this");

        // Act
        _store.Release(OtherPrinter, other);

        // Assert
        _store.StandingOffers().Should().Equal([(Printer, Path.GetFileName(file))], "a released offer is a transfer that ended");

        // Act
        _clock.Advance(TransferOfferStore.CollectWithin);

        // Assert
        _store.StandingOffers().Should().BeEmpty("an offer nobody collected in time is over, swept or not");
    }

    /// <summary>
    /// The queue's question - is this file still offered to this printer - is answered by the file and
    /// the printer together, and goes false on each way an offer leaves: revoked, released, or never
    /// collected in time.
    /// </summary>
    [Fact]
    public void AnOfferIsOfferedToItsPrinterUntilItLeaves()
    {
        // Arrange
        string file = WriteFile();
        string name = Path.GetFileName(file);
        string revoked = Offer(Printer, file);

        // Act, Assert
        _store.IsOffered(Printer, name).Should().BeTrue();
        _store.IsOffered(OtherPrinter, name).Should().BeFalse("the offer is bound to the printer it was made to");
        _store.IsOffered(Printer, "another.bgcode").Should().BeFalse();

        // Act
        _store.Revoke(revoked);

        // Assert
        _store.IsOffered(Printer, name).Should().BeFalse("a refused or failed send revokes its offer");

        // Act
        string released = Offer(Printer, file);
        _store.Release(Printer, released);

        // Assert
        _store.IsOffered(Printer, name).Should().BeFalse("a transfer's terminal event releases its offer");

        // Act
        Offer(Printer, file);
        _clock.Advance(TransferOfferStore.CollectWithin);

        // Assert
        _store.IsOffered(Printer, name).Should().BeFalse("an offer nobody collected is a command the printer never took");
    }

    /// <summary>
    /// An offer the printer collected still counts for a minute after the transfer ends, because the
    /// printer's report of the end reaches the event log later than the release reaches this store.
    /// One never collected is not given that minute: it was never a transfer.
    /// </summary>
    [Fact]
    public void ACollectedOfferCountsForAMinuteAfterItEnds()
    {
        // Arrange - one offer the printer opened, and one it never did
        string file = WriteFile();
        string name = Path.GetFileName(file);
        string collected = Offer(Printer, file);
        string uncollected = Offer(OtherPrinter, file);

        _store.TryOpen(collected, Printer, out ITransferContent? content).Should().BeTrue();
        content!.Dispose();

        // Act - both transfers end
        _store.Release(Printer, collected);
        _store.Release(OtherPrinter, uncollected);

        // Assert
        _store.IsOffered(Printer, name).Should().BeTrue("the end may not have reached the event log yet");
        _store.IsOffered(OtherPrinter, name).Should().BeFalse("an offer nobody opened was never a transfer");

        // Act
        _clock.Advance(TransferOfferStore.EndReportedWithin);

        // Assert
        _store.IsOffered(Printer, name).Should().BeFalse("by now the printer's report has been read");
    }

    /// <summary>
    /// What a firmware install asks: whether the printer may be pulling anything. A standing offer
    /// counts; one its transfer's end released does not, unlike for the queue.
    /// </summary>
    [Fact]
    public void AStandingOfferCountsUntilItsTransferEnds()
    {
        // Arrange
        string file = WriteFile();
        string name = Path.GetFileName(file);
        string token = Offer(Printer, file);

        // Act, Assert
        _store.HasStandingOffer(Printer).Should().BeTrue("a file is offered to that printer");
        _store.HasStandingOffer(OtherPrinter).Should().BeFalse("the offer is that printer's alone");

        // Act - the printer pulls it, and the transfer ends
        _store.TryOpen(token, Printer, out ITransferContent? content).Should().BeTrue();
        content!.Dispose();
        _store.Release(Printer, token);

        // Assert
        _store.HasStandingOffer(Printer).Should().BeFalse("its transfer has ended");
        _store.IsOffered(Printer, name).Should().BeTrue("while the queue's question still counts it for the minute");
    }

    private string Offer(int printerId)
    {
        return Offer(printerId, WriteFile());
    }

    private string Offer(int printerId, string path)
    {
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        _store.Offer(token, path, printerId).Should().NotBeNull();

        return token;
    }

    private string WriteFile()
    {
        string path = Path.Combine(_directory, $"{Guid.NewGuid():N}.gcode");
        File.WriteAllBytes(path, new byte[64]);

        return path;
    }
}
