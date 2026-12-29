using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Features.Audit;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Notifications;
using WingKitty.Core.Options;
using Xunit;

namespace WingKitty.UnitTests;

public sealed class Phase2GovernanceTests
{
    [Fact]
    public void AuthenticodePolicyValidator_EnforcesSignatureAndThumbprintAllowlist()
    {
        var allowedThumb = new string('a', 64);
        var otherThumb = new string('b', 64);
        var blobSha = new string('c', 64);

        var strictFeed = new Feed
        {
            Slug = "corp-prod",
            DisplayName = "Prod",
            RequireAuthenticode = true,
            AllowedAuthenticodeThumbprints = [allowedThumb],
        };

        // External URL without CAS blob -> rejected
        Assert.Throws<InvalidOperationException>(() =>
            AuthenticodePolicyValidator.ValidateForFeed(strictFeed, null, null, "x64-msi"));

        // Unsigned -> rejected
        Assert.Throws<InvalidOperationException>(() =>
            AuthenticodePolicyValidator.ValidateForFeed(
                strictFeed, blobSha, new InstallerAuthenticodeRecord { IsSigned = false }, "x64-msi"));

        // Signed but cryptographically invalid -> rejected
        Assert.Throws<InvalidOperationException>(() =>
            AuthenticodePolicyValidator.ValidateForFeed(
                strictFeed,
                blobSha,
                new InstallerAuthenticodeRecord
                {
                    IsSigned = true,
                    IsCryptographicallyValid = false,
                    Thumbprint = allowedThumb,
                },
                "x64-msi"));

        // Valid signature but untrusted thumbprint -> rejected
        Assert.Throws<InvalidOperationException>(() =>
            AuthenticodePolicyValidator.ValidateForFeed(
                strictFeed,
                blobSha,
                new InstallerAuthenticodeRecord
                {
                    IsSigned = true,
                    IsCryptographicallyValid = true,
                    Thumbprint = otherThumb,
                },
                "x64-msi"));

        // Expired signer certificate -> rejected
        Assert.Throws<InvalidOperationException>(() =>
            AuthenticodePolicyValidator.ValidateForFeed(
                strictFeed,
                blobSha,
                new InstallerAuthenticodeRecord
                {
                    IsSigned = true,
                    IsCryptographicallyValid = true,
                    Thumbprint = allowedThumb,
                    NotAfter = DateTimeOffset.UtcNow.AddDays(-1),
                },
                "x64-msi"));

        // Valid signature + matching allowlist thumbprint -> passes (explicit pinning)
        AuthenticodePolicyValidator.ValidateForFeed(
            strictFeed,
            blobSha,
            new InstallerAuthenticodeRecord
            {
                IsSigned = true,
                IsCryptographicallyValid = true,
                Thumbprint = allowedThumb,
                NotBefore = DateTimeOffset.UtcNow.AddDays(-1),
                NotAfter = DateTimeOffset.UtcNow.AddDays(30),
            },
            "x64-msi");

        // Feed requiring Authenticode without pinned thumbprints must reject self-signed or non-CodeSigning certs.
        var chainFeed = new Feed
        {
            Slug = "corp-chain",
            DisplayName = "Chain",
            RequireAuthenticode = true,
            AllowedAuthenticodeThumbprints = [],
        };

        Assert.Throws<InvalidOperationException>(() =>
            AuthenticodePolicyValidator.ValidateForFeed(
                chainFeed,
                blobSha,
                new InstallerAuthenticodeRecord
                {
                    IsSigned = true,
                    IsCryptographicallyValid = true,
                    IsChainTrusted = false,
                    HasCodeSigningEku = true,
                },
                "x64-msi"));

        Assert.Throws<InvalidOperationException>(() =>
            AuthenticodePolicyValidator.ValidateForFeed(
                chainFeed,
                blobSha,
                new InstallerAuthenticodeRecord
                {
                    IsSigned = true,
                    IsCryptographicallyValid = true,
                    IsChainTrusted = true,
                    HasCodeSigningEku = false,
                },
                "x64-msi"));

        AuthenticodePolicyValidator.ValidateForFeed(
            chainFeed,
            blobSha,
            new InstallerAuthenticodeRecord
            {
                IsSigned = true,
                IsCryptographicallyValid = true,
                IsChainTrusted = true,
                HasCodeSigningEku = true,
                NotBefore = DateTimeOffset.UtcNow.AddDays(-1),
                NotAfter = DateTimeOffset.UtcNow.AddDays(30),
            },
            "x64-msi");
    }

    [Fact]
    public void NetworkOptions_KnownProxyNetworks_DefaultsToLoopbackOnly()
    {
        var defaults = new NetworkOptions().KnownProxyNetworks;
        Assert.Equal(["127.0.0.1/32", "::1/128"], defaults);
    }

    [Fact]
    public void FeedService_ValidateAndNormalizeThumbprints_CleansColonsAndRejectsSha1AndInvalid()
    {
        var sha256WithColons = string.Join(':', Enumerable.Repeat("AB", 32));
        var normalized = FeedService.ValidateAndNormalizeThumbprints([sha256WithColons]);

        Assert.Single(normalized);
        Assert.Equal(string.Concat(Enumerable.Repeat("ab", 32)), normalized[0]);

        Assert.Throws<ArgumentException>(() => FeedService.ValidateAndNormalizeThumbprints([new string('a', 40)]));
        Assert.Throws<ArgumentException>(() => FeedService.ValidateAndNormalizeThumbprints(["not-a-valid-hex"]));
    }

    [Fact]
    public void AuditService_EntryHashAndSyslog_AreDeterministicAndTamperSensitive()
    {
        var evt = new AuditEvent
        {
            Id = Guid.Parse("01960000-0000-7000-8000-000000000001"),
            Timestamp = new DateTimeOffset(2026, 12, 27, 1, 0, 0, TimeSpan.Zero),
            ActorName = "admin",
            Action = "package.promoted",
            ResourceType = "PackageVersion",
            ResourceId = "prod/Contoso.App@1.0.0",
            SourceIp = "10.0.0.5",
            PreviousHashSha512 = AuditService.GenesisHash,
        };

        var hash1 = AuditService.ComputeEntryHashSha512(evt);
        var hash2 = AuditService.ComputeEntryHashSha512(evt);
        Assert.Equal(128, hash1.Length);
        Assert.Equal(hash1, hash2);

        evt.EntryHashSha512 = hash1;
        var syslog = AuditService.FormatRfc5424Line(evt);
        Assert.StartsWith("<134>1 2026-12-27T01:00:00.000000Z wingkitty audit - package.promoted ", syslog,
            StringComparison.Ordinal);
        Assert.Contains($"sha512=\"{hash1}\"", syslog, StringComparison.Ordinal);

        // Tampering any field alters the SHA-512 digest.
        evt.ActorName = "mallory";
        Assert.NotEqual(hash1, AuditService.ComputeEntryHashSha512(evt));

        // Canonical JSON-array framing prevents pipe-delimiter collisions between adjacent fields.
        var a = new AuditEvent
        {
            Id = evt.Id,
            SequenceNumber = 1,
            Timestamp = evt.Timestamp,
            ActorName = "alice|pkg",
            Action = "publish",
            ResourceType = "Feed",
            ResourceId = "prod",
            PreviousHashSha512 = AuditService.GenesisHash,
        };
        var b = new AuditEvent
        {
            Id = evt.Id,
            SequenceNumber = 1,
            Timestamp = evt.Timestamp,
            ActorName = "alice",
            Action = "pkg|publish",
            ResourceType = "Feed",
            ResourceId = "prod",
            PreviousHashSha512 = AuditService.GenesisHash,
        };
        Assert.NotEqual(AuditService.ComputeEntryHashSha512(a), AuditService.ComputeEntryHashSha512(b));
    }

    [Fact]
    public void NotificationChannels_BuildValidWebhookDiscordAndSlackPayloads()
    {
        var evt = new NotificationEvent(
            NotificationEventTypes.PackageQuarantined,
            "Contoso.App 1.0.0 quarantined",
            "Failed security scan",
            new DateTimeOffset(2026, 12, 27, 2, 0, 0, TimeSpan.Zero),
            new Dictionary<string, string> { ["Feed"] = "corp-prod" });

        var webhookJson = GenericWebhookChannel.BuildPayloadJson(evt);
        using (var doc = JsonDocument.Parse(webhookJson))
            Assert.Equal("package.quarantined", doc.RootElement.GetProperty("eventType").GetString());

        var discordJson = DiscordNotificationChannel.BuildPayloadJson(evt, "WingKittyBot");
        using (var doc = JsonDocument.Parse(discordJson))
        {
            Assert.Equal("WingKittyBot", doc.RootElement.GetProperty("username").GetString());
            Assert.Equal(0xDC2626, doc.RootElement.GetProperty("embeds")[0].GetProperty("color").GetInt32());
        }

        var slackJson = SlackCompatibleChannel.BuildPayloadJson(evt, "#secops", "WingKitty");
        using (var doc = JsonDocument.Parse(slackJson))
        {
            Assert.Equal("#secops", doc.RootElement.GetProperty("channel").GetString());
            Assert.Equal("#dc2626", doc.RootElement.GetProperty("attachments")[0].GetProperty("color").GetString());
        }
    }

    [Fact]
    public async Task NotificationChannels_BlockOutboundWhenAirGapEnabled()
    {
        var ct = TestContext.Current.CancellationToken;
        var airGapOpts = Options.Create(new WingKittyOptions
        {
            Network = new NetworkOptions { AirGap = true },
        });

        var smtp = new SmtpNotificationChannel(airGapOpts);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            smtp.SendAsync(
                "{\"host\":\"smtp.corp.local\",\"fromAddress\":\"a@b.local\",\"toAddresses\":\"c@b.local\"}",
                new NotificationEvent("notification.test", "T", "M", DateTimeOffset.UtcNow),
                ct));
    }

    [Theory]
    [InlineData("0.0.0.0", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("::", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("64:ff9b::1.2.3.4", true)]
    [InlineData("2002::1", true)]
    [InlineData("93.184.216.34", false)]
    public void NotificationChannelHelpers_SsrfBlocklist_BlocksPrivateAndReservedRanges(string ip, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, NotificationChannelHelpers.IsBlockedNetworkAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public void NotificationChannelHelpers_RejectsReservedCustomHeaders()
    {
        Assert.Throws<ArgumentException>(() => NotificationChannelHelpers.ValidateCustomHeader("Host", "evil.local"));
        Assert.Throws<ArgumentException>(() =>
            NotificationChannelHelpers.ValidateCustomHeader("X-WingKitty-Signature-256", "forged"));
        NotificationChannelHelpers.ValidateCustomHeader("X-Api-Key", "valid-token");
    }
}
