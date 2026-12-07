namespace Threadsmith.CoreRuntime.Tests.Planning;

using System.Collections.Concurrent;
using Threadsmith.Context;
using Threadsmith.Core;

/// <summary>Captures committed evidence before run completion releases its resident ownership.</summary>
internal sealed class EvidenceRecorder : IAsyncDisposable
{
    private readonly ConcurrentQueue<Evidence> _items = new();
    private readonly IDomainEventSubscription _subscription;

    public EvidenceRecorder(IDomainEventStream events, IEvidenceStore store)
    {
        _subscription = events.Subscribe(async (notification, cancellationToken) =>
        {
            if (notification is EvidenceAdded added
                && await store.FindAsync(added.SessionId, added.EvidenceId, cancellationToken) is { } evidence)
            {
                _items.Enqueue(evidence);
            }
        });
    }

    public IReadOnlyList<Evidence> Items => _items.ToArray();

    public ValueTask DisposeAsync() => _subscription.DisposeAsync();
}
