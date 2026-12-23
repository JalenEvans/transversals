namespace Transversals.GuestAgent.Semantics;

/// <summary>
/// Holds the current snapshot's elements by id and releases them when they are replaced or disposed. It owns
/// each distinct instance (by reference): <see cref="Replace"/> releases every old instance that the new map does
/// not also hold, once, however many ids it had; an instance in both maps is carried over. A release hook that
/// throws does not stop the others and does not escape. Generic over object, so it runs where UIA is unavailable.
/// </summary>
internal sealed class UiaElementRegistry : IDisposable
{
    private readonly Action<object> _release;
    private readonly object _gate = new();
    private Dictionary<string, object> _elements = new(StringComparer.Ordinal);
    private bool _disposed;

    internal UiaElementRegistry(Action<object> release)
    {
        _release = release ?? throw new ArgumentNullException(nameof(release));
    }

    internal int Count
    {
        get
        {
            lock (_gate) return _elements.Count;
        }
    }

    internal object? Get(string id)
    {
        lock (_gate) return _elements.GetValueOrDefault(id);
    }

    internal void Replace(IReadOnlyDictionary<string, object> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        List<object> dropped;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            HashSet<object> kept = new(next.Values, ReferenceEqualityComparer.Instance);
            dropped = Distinct(_elements.Values).Where(element => !kept.Contains(element)).ToList();
            _elements = new Dictionary<string, object>(next, StringComparer.Ordinal);
        }

        ReleaseEach(dropped);
    }

    public void Dispose()
    {
        List<object> held;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            held = Distinct(_elements.Values);
            _elements = new Dictionary<string, object>(StringComparer.Ordinal);
        }

        ReleaseEach(held);
    }

    private static List<object> Distinct(IEnumerable<object> elements) =>
        elements.Where(element => element is not null).Distinct(ReferenceEqualityComparer.Instance).ToList()!;

    private void ReleaseEach(List<object> elements)
    {
        foreach (object element in elements)
        {
            try
            {
                _release(element);
            }
            catch (Exception)
            {
                // A failed release must not keep the others alive or fail the snapshot that replaced them.
            }
        }
    }
}
