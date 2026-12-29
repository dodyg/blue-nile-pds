using System.Net.Http.Headers;
using System.Text.Json;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.Sequencer;
using BlueNilePds.Pds.Sequencer.Types;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueNilePds.Host.Tests;

public class SequencerTests
{
    private static readonly TestWebAppFactory Factory = new();
    private HttpClient Client => Factory.CreateClient();

    private string UniqueHandle() => $"u{Guid.NewGuid():N}"[..10] + ".test";
    private string UniqueEmail() => $"e{Guid.NewGuid():N}"[..12] + "@test.test";

    private async Task<AccountInfo> CreateAccountAsync()
    {
        return await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());
    }

    private async Task CreatePostAsync(AccountInfo account)
    {
        var body = new Dictionary<string, object?>
        {
            ["repo"] = account.Did,
            ["collection"] = "app.bsky.feed.post",
            ["record"] = new Dictionary<string, object?>
            {
                ["$type"] = "app.bsky.feed.post",
                ["text"] = $"Seq test {Guid.NewGuid():N}"[..15],
                ["createdAt"] = DateTime.UtcNow.ToString("o")
            }
        };
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.createRecord")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var response = await Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    private async Task<List<BlueNilePds.Pds.Sequencer.Db.RepoSeq>> GetSequencerEventsAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<BlueNilePds.Pds.Sequencer.Db.SequencerDb>>();
        using var db = await factory.CreateDbContextAsync();
        return await db.RepoSeqs.OrderBy(e => e.Seq).ToListAsync();
    }

    [Test]
    public async Task Outbox_AtACurrentCursor_LeavesOutOlderEventsThatArriveLate()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var sequencer = scope.ServiceProvider.GetRequiredService<SequencerRepository>();
        // Ahead of every event, so nothing is left to read back.
        const int cursor = 1_000_000;
        var source = new LateEvents();
        var outbox = new Outbox(sequencer, source, new OutboxOpts(10), Microsoft.Extensions.Logging.Abstractions.NullLogger<Outbox>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = System.Net.WebSockets.WebSocket.CreateFromStream(new MemoryStream(), new System.Net.WebSockets.WebSocketCreationOptions { IsServer = true });
        await using var events = outbox.EventsAsync(cursor, timeout.Token, socket).GetAsyncEnumerator(timeout.Token);

        var first = events.MoveNextAsync().AsTask();
        await source.Subscribed.Task.WaitAsync(timeout.Token);
        source.Send(At(cursor - 1), At(cursor), At(cursor + 1));

        await Assert.That(await first).IsTrue();
        await Assert.That(events.Current.Seq).IsEqualTo(cursor + 1);

        static ISeqEvt At(int seq) => new TypedAccountEvt
        {
            Seq = seq, Time = DateTime.UtcNow,
            Evt = new AccountEvt { Did = TestWebAppFactory.TestDid, Active = true, Status = null }
        };
    }

    [Test]
    public async Task Outbox_WithoutACursor_StartsAtWhatComesNext()
    {
        await CreateAccountAsync();
        await using var scope = Factory.Services.CreateAsyncScope();
        var sequencer = scope.ServiceProvider.GetRequiredService<SequencerRepository>();
        var next = (await sequencer.CurrentAsync())!.Value + 1000;
        var source = new LateEvents();
        var outbox = new Outbox(sequencer, source, new OutboxOpts(10), Microsoft.Extensions.Logging.Abstractions.NullLogger<Outbox>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = System.Net.WebSockets.WebSocket.CreateFromStream(new MemoryStream(), new System.Net.WebSockets.WebSocketCreationOptions { IsServer = true });
        await using var events = outbox.EventsAsync(null, timeout.Token, socket).GetAsyncEnumerator(timeout.Token);

        var first = events.MoveNextAsync().AsTask();
        await source.Subscribed.Task.WaitAsync(timeout.Token);
        source.Send(new TypedAccountEvt { Seq = next, Time = DateTime.UtcNow, Evt = new AccountEvt { Did = TestWebAppFactory.TestDid, Active = true, Status = null } });

        await Assert.That(await first).IsTrue();
        await Assert.That(events.Current.Seq).IsEqualTo(next);
    }

    [Test]
    public async Task Poller_AfterARestart_DoesNotSendTheHistoryAgain()
    {
        await CreateAccountAsync();
        await using var scope = Factory.Services.CreateAsyncScope();
        var last = (await scope.ServiceProvider.GetRequiredService<SequencerRepository>().CurrentAsync())!.Value;
        using var poller = new BlueNilePds.Host.Services.SequencerPollingService(
            scope.ServiceProvider.GetRequiredService<IDbContextFactory<BlueNilePds.Pds.Sequencer.Db.SequencerDb>>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<BlueNilePds.Host.Services.SequencerPollingService>.Instance);
        var sent = new TaskCompletionSource<ISeqEvt[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        poller.OnEvents += (_, events) => sent.TrySetResult(events);

        await poller.StartAsync(CancellationToken.None);
        await CreateAccountAsync();
        var first = await sent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await poller.StopAsync(CancellationToken.None);

        await Assert.That(first.Min(item => item.Seq)).IsGreaterThan(last);
    }

    private sealed class LateEvents : ISequencerEventSource
    {
        private EventHandler<ISeqEvt[]>? _handler;
        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<ISeqEvt[]> OnEvents
        {
            add
            {
                _handler += value;
                Subscribed.TrySetResult();
            }
            remove => _handler -= value;
        }
        public void Send(params ISeqEvt[] events) => _handler?.Invoke(this, events);
    }

    [Test]
    public async Task Sequencer_EventsCreated()
    {
        await CreateAccountAsync();

        var events = await GetSequencerEventsAsync();
        await Assert.That(events.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Sequencer_AccountEvent()
    {
        await CreateAccountAsync();

        var events = await GetSequencerEventsAsync();
        var accountEvents = events.Where(e => e.EventType == BlueNilePds.Pds.Sequencer.Db.RepoSeqEventType.Account).ToList();
        await Assert.That(accountEvents.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Sequencer_CommitEvent()
    {
        var account = await CreateAccountAsync();
        await CreatePostAsync(account);

        var events = await GetSequencerEventsAsync();
        var commitEvents = events.Where(e => e.EventType == BlueNilePds.Pds.Sequencer.Db.RepoSeqEventType.Append).ToList();
        await Assert.That(commitEvents.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Sequencer_IdentityEvent()
    {
        await CreateAccountAsync();

        var events = await GetSequencerEventsAsync();
        var identityEvents = events.Where(e => e.EventType == BlueNilePds.Pds.Sequencer.Db.RepoSeqEventType.Identity).ToList();
        await Assert.That(identityEvents.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Sequencer_CursorIncreases()
    {
        var account = await CreateAccountAsync();
        await CreatePostAsync(account);
        await CreatePostAsync(account);

        var events = await GetSequencerEventsAsync();
        await Assert.That(events.Count).IsGreaterThan(1);
        for (int i = 1; i < events.Count; i++)
        {
            await Assert.That(events[i].Seq).IsGreaterThan(events[i - 1].Seq);
        }
    }
}
