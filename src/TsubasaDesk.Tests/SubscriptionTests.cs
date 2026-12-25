using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Networking;
using TsubasaDesk.Core.Storage;

namespace TsubasaDesk.Tests;

public sealed class SubscriptionTests
{
    private const string DirectA = "tsubasa://secret-a@node-a.example:15300?look=quic&sni=www.example.com#Direct%20A";
    private const string DirectB = "tsubasa://secret-b@node-b.example:15301?transport=tcp&obfs=tls#Direct%20B";

    [Fact]
    public void Subscription_parser_accepts_plain_and_base64_bodies_and_skips_invalid_lines()
    {
        var plain = $"# comment\n{DirectA}\nnot-a-link\ntsubasa://broken/no-port\n{DirectB}\n";

        var parsed = SubscriptionParser.Parse(plain);

        Assert.Equal(2, parsed.Profiles.Count);
        Assert.Equal("Direct A", parsed.Profiles[0].Name);
        Assert.Equal("quic", parsed.Profiles[0].Look);
        Assert.Equal("www.example.com", parsed.Profiles[0].Sni);
        Assert.Equal("Direct B", parsed.Profiles[1].Name);
        Assert.Equal("tls", parsed.Profiles[1].ObfsPrefix);
        Assert.True(parsed.Profiles[1].Obfs);
        Assert.Single(parsed.Warnings);

        var wrapped = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{DirectA}\n{DirectB}\n"));
        var rawBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{DirectA}\n{DirectB}\n"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var wrappedBase64 = string.Join("\n", rawBase64.Chunk(24).Select(c => new string(c)));

        Assert.Equal(2, SubscriptionParser.Parse(wrapped).Profiles.Count);
        Assert.Equal(2, SubscriptionParser.Parse(wrappedBase64).Profiles.Count);
        Assert.Throws<SubscriptionFormatException>(() => SubscriptionParser.Parse("just some text"));
        Assert.Throws<SubscriptionFormatException>(() => SubscriptionParser.Parse(""));
        Assert.Throws<SubscriptionFormatException>(() => SubscriptionParser.Parse("tsubasa://broken/no-port"));
    }

    [Fact]
    public async Task Subscription_client_fetches_plain_body_and_rejects_bad_urls_and_http_errors()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requestSeen = "";
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            requestSeen = await reader.ReadLineAsync() ?? "";
            string? header;
            do { header = await reader.ReadLineAsync(); } while (!string.IsNullOrEmpty(header));
            var body = Encoding.UTF8.GetBytes(DirectA + "\n" + DirectB + "\n");
            var head = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            await stream.WriteAsync(body);
            await stream.FlushAsync();
        });
        try
        {
            using var subscriptionClient = new SubscriptionClient();
            var result = await subscriptionClient.FetchAsync($"http://127.0.0.1:{port}/subscribe?token=abc");
            await server.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, result.Profiles.Count);
            Assert.Contains($"/subscribe?token=abc", requestSeen);
            await Assert.ThrowsAsync<SubscriptionFormatException>(() => subscriptionClient.FetchAsync("ftp://example.test/list"));
            await Assert.ThrowsAsync<SubscriptionFormatException>(() => subscriptionClient.FetchAsync("not a url"));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void Repository_syncs_subscription_preserves_ids_and_local_preferences_and_removes_dropped_nodes()
    {
        using var dir = new TemporaryDirectory("subscription-sync");
        var store = new ProfileStore(dir.Path, new FakeProtector());
        var repo = new ProfileRepository(store);
        const string url = "https://subscription.example.test/list?token=very-private-token";
        var firstA = TestProfiles.Valid("Line A");
        firstA.Id = Guid.NewGuid().ToString();
        firstA.Servers = ["a.example.test:15300"];
        firstA.Password = "password-one";
        var firstB = TestProfiles.Valid("Line B");
        firstB.Id = Guid.NewGuid().ToString();
        firstB.Servers = ["b.example.test:15300"];
        firstB.Password = "password-b";
        var timestamp = new DateTimeOffset(2026, 12, 25, 20, 0, 0, TimeSpan.FromHours(8));

        var first = repo.SyncSubscription(null, "测试订阅", url, [firstA, firstB], timestamp);

        Assert.True(first.SubscriptionCreated);
        Assert.Equal(2, first.Added);
        Assert.Equal(0, first.Updated);
        Assert.Equal(0, first.Removed);
        Assert.Equal(2, repo.State.Profiles.Count);
        Assert.Equal("测试订阅", repo.Subscriptions[0].Name);
        var storedA = repo.State.Profiles.Single(p => p.Name == "Line A");
        var editedA = storedA.Clone();
        editedA.AutoSystemProxy = false;
        editedA.BypassMainland = false;
        Assert.True(repo.Update(editedA));
        Assert.DoesNotContain("very-private-token",
            Encoding.UTF8.GetString(File.ReadAllBytes(store.FilePath)), StringComparison.Ordinal);

        var secondA = storedA.Clone();
        secondA.Password = "password-rotated";
        secondA.WireMtu = 1400;
        var secondC = TestProfiles.Valid("Line C");
        secondC.Id = Guid.NewGuid().ToString();
        secondC.Servers = ["c.example.test:15300"];
        var second = repo.SyncSubscription(first.Subscription.Id, "测试订阅", url, [secondA, secondC], timestamp.AddHours(1));

        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.False(second.SubscriptionCreated);
        Assert.Equal(1, second.Added);
        Assert.Equal(1, second.Updated);
        Assert.Equal(1, second.Removed);
        var finalA = repo.State.Profiles.Single(p => p.Name == "Line A");
        Assert.Equal(storedA.Id, finalA.Id);
        Assert.Equal("password-rotated", finalA.Password);
        Assert.Equal(1400, finalA.WireMtu);
        Assert.False(finalA.AutoSystemProxy);
        Assert.False(finalA.BypassMainland);
        Assert.DoesNotContain(repo.State.Profiles, p => p.Name == "Line B");
        Assert.Contains(repo.State.Profiles, p => p.Name == "Line C");
        Assert.Equal(2, second.Subscription.ProfileIds.Count);
        Assert.Equal(timestamp.AddHours(1), second.Subscription.LastUpdatedAt);

        var reopened = new ProfileRepository(new ProfileStore(dir.Path, new FakeProtector()));
        Assert.Single(reopened.Subscriptions);
        Assert.Equal(first.Subscription.Id, reopened.Subscriptions[0].Id);
        Assert.Equal(2, reopened.State.Profiles.Count);
        Assert.True(reopened.RemoveSubscription(first.Subscription.Id));
        Assert.Empty(reopened.State.Profiles);
        Assert.Empty(reopened.Subscriptions);
    }

    [Fact]
    public void Repository_batch_import_dedupes_and_updates_existing_nodes()
    {
        using var dir = new TemporaryDirectory("batch-import");
        var repo = new ProfileRepository(new ProfileStore(dir.Path, new FakeProtector()));
        var a = TestProfiles.Valid("Batch A");
        a.Id = Guid.NewGuid().ToString();
        a.Servers = ["batch-a.example.test:15300"];
        var b = TestProfiles.Valid("Batch B");
        b.Id = Guid.NewGuid().ToString();
        b.Servers = ["batch-b.example.test:15300"];

        var first = repo.ImportMany([a, b]);

        Assert.Equal(2, first.Added);
        Assert.Equal(0, first.Updated);
        Assert.Equal(2, repo.State.Profiles.Count);
        Assert.Equal(first.Profiles[0].Id, repo.State.SelectedId);
        var originalId = repo.State.Profiles.Single(p => p.Name == "Batch A").Id;
        var updatedA = a.Clone();
        updatedA.Id = Guid.NewGuid().ToString();
        updatedA.Password = "rotated-password";
        var c = TestProfiles.Valid("Batch C");
        c.Id = Guid.NewGuid().ToString();
        c.Servers = ["batch-c.example.test:15300"];

        var second = repo.ImportMany([updatedA, c]);

        Assert.Equal(1, second.Added);
        Assert.Equal(1, second.Updated);
        Assert.Equal(3, repo.State.Profiles.Count);
        var finalA = repo.State.Profiles.Single(p => p.Name == "Batch A");
        Assert.Equal(originalId, finalA.Id);
        Assert.Equal("rotated-password", finalA.Password);
    }

    [Fact]
    public void Backup_mapping_persists_resolves_with_exclusions_and_is_cleaned_when_a_node_is_deleted()
    {
        using var dir = new TemporaryDirectory("failover-map");
        var repo = new ProfileRepository(new ProfileStore(dir.Path, new FakeProtector()));
        var primary = TestProfiles.Valid("Primary");
        primary.Id = Guid.NewGuid().ToString();
        primary.Servers = ["primary.example.test:15300"];
        var backup = TestProfiles.Valid("Backup");
        backup.Id = Guid.NewGuid().ToString();
        backup.Servers = ["backup.example.test:15300"];
        repo.ImportMany([primary, backup]);
        var primaryId = repo.State.Profiles.Single(p => p.Name == "Primary").Id;
        var backupId = repo.State.Profiles.Single(p => p.Name == "Backup").Id;

        Assert.True(repo.SetBackup(primaryId, backupId));
        Assert.Equal(backupId, repo.GetBackupId(primaryId));
        Assert.Equal("Backup", repo.ResolveBackup(primaryId)?.Name);
        Assert.Null(repo.ResolveBackup(primaryId, new HashSet<string> { backupId }));
        Assert.False(repo.SetBackup(primaryId, primaryId));
        Assert.False(repo.SetBackup(primaryId, "missing-profile"));

        var reopened = new ProfileRepository(new ProfileStore(dir.Path, new FakeProtector()));
        Assert.Equal(backupId, reopened.GetBackupId(primaryId));
        reopened.Delete(backupId);
        Assert.Null(reopened.GetBackupId(primaryId));
        Assert.True(reopened.SetBackup(primaryId, null));
        Assert.Null(reopened.GetBackupId(primaryId));
    }
}
