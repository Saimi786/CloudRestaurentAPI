namespace CloudRestaurent.Application.Common.Abstractions;

/// <summary>
/// A command that moves money, stock or anything counted. These run one at a time per tenant
/// and inside one transaction: two tills selling the same item must both come off the shelf,
/// a refund button pressed twice must pay once, and a sale whose ledger entry fails must not
/// half exist.
/// </summary>
public interface IExclusiveCommand;

/// <summary>
/// Work that must wait until the data is really saved, such as telling the kitchen screens to
/// reload. Runs straight away when nothing is in progress.
/// </summary>
public sealed class AfterCommitQueue
{
    private readonly List<Func<Task>> _pending = [];
    public bool Deferring { get; private set; }

    public Task RunAsync(Func<Task> work)
    {
        if (!Deferring) return work();
        _pending.Add(work);
        return Task.CompletedTask;
    }

    public void Begin() => Deferring = true;

    /// <summary>Forget everything queued: the work it announced never happened.</summary>
    public void Abandon()
    {
        Deferring = false;
        _pending.Clear();
    }

    public async Task FlushAsync()
    {
        Deferring = false;
        var work = _pending.ToList();
        _pending.Clear();
        foreach (var w in work) await w();
    }
}
