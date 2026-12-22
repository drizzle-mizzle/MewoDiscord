using MewoDiscord.Chat;
using MewoDiscord.Chat.History;
using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Tests.Chat;

[Trait("Category", "Offline")]
public class PublicationQueueTests
{
    private readonly Clock _time = new();

    [Fact]
    public void ПодтверждениеПривязаноККнопкеАвторуИПоказаннымБайтам()
    {
        var queue = new PublicationQueue<string>(_time);
        var ticket = Offer(queue);
        using var job = new ReportJob();
        var key = ticket.Key;
        Assert.Null(queue.Begin(key, 1, 2, 5, 6, false, job));
        Assert.Null(queue.Begin(key, 2, 2, 5, 4, true, job));
        Assert.Null(queue.Begin(key, 1, 3, 5, 4, true, job));
        Assert.Null(queue.Begin(key, 1, 2, 6, 4, true, job));
        Assert.Same(ticket, queue.Begin(key, 1, 2, 5, 4, false, job));
        Assert.Null(queue.Begin(key, 1, 2, 5, 6, true, job));
        Assert.Null(queue.Claim(key, 1, 2, 5, 4, false));
        var draft = new PublicationDraft(["раз", "два"], [new([1, 2], "image/png", null)]);
        Assert.Equal(3, draft.Count);
        Assert.True(queue.Ready(ticket, 7, draft));
        Assert.False(queue.Ready(ticket, 7, new(["подмена"], [])));
        Assert.Null(queue.Claim(key, 1, 2, 5, 4, false));
        Assert.Null(queue.Claim(key, 1, 2, 7, 6, false));
        Assert.Null(queue.Claim(key, 1, 3, 7, 4, false));
        Assert.Null(queue.Claim(key, 2, 2, 7, 4, false));
        Assert.Null(queue.Claim(key, 1, 2, 7, 6, true));
        var sent = 0;
        Parallel.For(0, 20, _ =>
        {
            if (queue.Claim(key, 1, 2, 7, 4, false) is { } claimed)
            {
                Assert.Same(draft, claimed.Draft);
                Interlocked.Increment(ref sent);
            }
        });
        Assert.Equal(1, sent);
        Assert.Null(queue.Claim(key, 1, 2, 7, 4, true));
        queue.Close(ticket);
        Assert.Null(queue.Claim(key, 1, 2, 7, 4, false));
    }

    [Fact]
    public void АдминистраторПроверяетОтСвоегоИмениБезПередачиКнопкиИнициатору()
    {
        var queue = new PublicationQueue<string>(_time);
        var ticket = Offer(queue, adminOnly: true);
        using var job = new ReportJob();
        Assert.Null(queue.Begin(ticket.Key, 1, 2, 5, 4, false, job));
        Assert.Same(ticket, queue.Begin(ticket.Key, 1, 2, 5, 8, true, job));
        Assert.Equal(4UL, ticket.Id.Owner);
        Assert.Equal(8UL, ticket.Reviewer);
        Assert.True(queue.Ready(ticket, 6, new(["ответ"], [])));
        Assert.Null(queue.Claim(ticket.Key, 1, 2, 6, 4, false));
        Assert.Null(new PublicationQueue<string>(_time).Claim(ticket.Key, 1, 2, 6, 8, false));
        Assert.Same(ticket, queue.Claim(ticket.Key, 1, 2, 6, 8, false));
    }

    [Fact]
    public void ОтменаПрерываетВычислениеИЗапрещаетПозднийОтвет()
    {
        var queue = new PublicationQueue<string>(_time);
        var ticket = Offer(queue);
        using var job = new ReportJob();
        queue.Begin(ticket.Key, 1, 2, 5, 4, false, job);
        Assert.Same(ticket, queue.Claim(ticket.Key, 1, 2, 5, 4, true));
        Assert.True(job.Token.IsCancellationRequested);
        Assert.False(queue.Ready(ticket, 6, new(["ответ"], [])));
        Assert.Null(queue.Claim(ticket.Key, 1, 2, 6, 4, false));
    }

    [Fact]
    public void ПятьМинутОтсчитываютсяПослеПодготовки()
    {
        var queue = new PublicationQueue<string>(_time);
        var ticket = Offer(queue);
        using var job = new ReportJob();
        queue.Begin(ticket.Key, 1, 2, 5, 4, false, job);
        _time.Advance(6);
        Assert.True(queue.Ready(ticket, 6, new(["ответ"], [])));
        _time.Advance(5);
        Assert.Null(queue.Claim(ticket.Key, 1, 2, 6, 4, false));
        var unused = Offer(queue);
        _time.Advance(6);
        Assert.Null(queue.Begin(unused.Key, 1, 2, 5, 4, false, job));
    }

    [Fact]
    public void ОчередьОграниченаПоПамятиИЧислуПроверяющих()
    {
        var queue = new PublicationQueue<string>(_time);
        using var first = new ReportJob();
        using var second = new ReportJob();
        using var third = new ReportJob();
        var ticket = Offer(queue);
        Assert.Null(queue.Offer(ticket.Id, "копия"));
        var next = Offer(queue, 9);
        var waiting = Offer(queue, 10);
        Assert.NotNull(queue.Begin(ticket.Key, 1, 2, 5, 4, false, first));
        Assert.Null(queue.Begin(next.Key, 1, 2, 5, 4, false, second));
        Assert.NotNull(queue.Begin(next.Key, 1, 2, 5, 6, true, second));
        Assert.Null(queue.Begin(waiting.Key, 1, 2, 5, 7, true, third));
        var image = new ChatGptClient.GeneratedImage(new byte[PublicationDraft.MaxBytes], "image/png", null);
        Assert.False(queue.Ready(ticket, 7, new(["текст"], [image])));
        Assert.False(new PublicationDraft([], [image]).Fits(1024));
        Assert.False(new PublicationDraft([], []).Fits(1024));
        Assert.True(queue.Ready(ticket, 7, new([], [image])));
        queue.Close(ticket);
        Assert.NotNull(queue.Begin(waiting.Key, 1, 2, 5, 7, true, third));
        _time.Advance(12);
        queue.Sweep();
        Assert.True(second.Cancelled);
        Assert.True(third.Cancelled);
    }

    private static PublicationQueue<string>.Ticket Offer(PublicationQueue<string> queue, ulong request = 3, bool adminOnly = false)
    {
        var ticket = queue.Offer(new(1, 2, request, 4, adminOnly), "исходный запрос")!;
        ticket.Message = 5;
        return ticket;
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(int minutes) => _now = _now.AddMinutes(minutes);
    }
}
