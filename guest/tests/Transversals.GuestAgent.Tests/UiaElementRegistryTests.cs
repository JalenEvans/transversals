using System.Reflection;
using Xunit.Sdk;

namespace Transversals.GuestAgent.Tests;

// The registry holds the native (COM) elements of the current snapshot by id and releases them when a snapshot
// is replaced. It is generic over object with an Action<object> release hook, so it runs on macOS.
//
// Rule under test: the registry owns each distinct element INSTANCE (by reference) it holds.
//  - Replace(next) swaps in the new map atomically and releases every old instance that is not also in the
//    new map, each exactly once, even if it was held under several ids. An instance present in both maps is
//    carried over: not released, and resolvable under its new id.
//  - Old ids stop resolving. The first Replace on an empty registry releases nothing.
//  - Dispose releases everything still held, once; later calls release nothing.
//  - A release hook that throws does not stop other releases and does not escape Replace/Dispose.
public sealed class UiaElementRegistryTests
{
    // Registry ownership rule (see the class comment).
    [Fact]
    public void Replacing_a_snapshot_releases_the_old_elements_exactly_once()
    {
        Registry registry = new();
        object a = new(), b = new(), c = new();
        registry.Replace(("a", a), ("b", b));

        registry.Replace(("c", c));

        Assert.Equal(2, registry.Released.Count);
        Assert.Equal(1, registry.Released.Count(item => ReferenceEquals(item, a)));
        Assert.Equal(1, registry.Released.Count(item => ReferenceEquals(item, b)));
        Assert.Same(c, registry.Get("c"));
        Assert.Null(registry.Get("a"));
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public void First_snapshot_releases_nothing()
    {
        Registry registry = new();

        registry.Replace(("a", new object()));

        Assert.Empty(registry.Released);
    }

    [Fact]
    public void An_element_still_referenced_by_the_new_snapshot_is_carried_over_not_released()
    {
        Registry registry = new();
        object kept = new(), dropped = new();
        registry.Replace(("old-kept", kept), ("old-dropped", dropped));

        registry.Replace(("new-kept", kept));

        Assert.Equal([dropped], registry.Released);
        Assert.Same(kept, registry.Get("new-kept"));
    }

    [Fact]
    public void An_element_registered_under_two_ids_is_released_once()
    {
        Registry registry = new();
        object shared = new();
        registry.Replace(("one", shared), ("two", shared));

        registry.Replace();

        Assert.Equal([shared], registry.Released);
    }

    [Fact]
    public void Dispose_releases_what_is_held_once()
    {
        Registry registry = new();
        object a = new(), b = new();
        registry.Replace(("a", a), ("b", b));

        registry.Dispose();
        registry.Dispose();

        Assert.Equal(2, registry.Released.Count);
        Assert.Contains(a, registry.Released);
        Assert.Contains(b, registry.Released);
    }

    [Fact]
    public void A_failing_release_does_not_stop_the_others_or_escape()
    {
        Registry registry = new(failFor: item => item is string);
        object ok = new();
        registry.Replace(("bad", "boom"), ("ok", ok));

        registry.Replace();

        Assert.Contains(ok, registry.Released);
    }

    private sealed class Registry
    {
        private static readonly Type RegistryType =
            typeof(Transversals.GuestAgent.Semantics.WindowsUiaBackend).Assembly
                .GetType("Transversals.GuestAgent.Semantics.UiaElementRegistry")
            ?? throw new XunitException(
                "Missing seam: Transversals.GuestAgent.Semantics.UiaElementRegistry(Action<object> release).");

        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private readonly object _instance;

        public Registry(Func<object, bool>? failFor = null)
        {
            Action<object> release = item =>
            {
                Released.Add(item);
                if (failFor?.Invoke(item) == true) throw new InvalidOperationException("release failed");
            };
            _instance = Activator.CreateInstance(RegistryType, Any, null, [release], null)!;
        }

        public List<object> Released { get; } = [];

        public int Count => (int)RegistryType.GetProperty("Count", Any)!.GetValue(_instance)!;

        // Replace(IReadOnlyDictionary<string, object> next)
        public void Replace(params (string Id, object Element)[] next)
        {
            Dictionary<string, object> map = new(StringComparer.Ordinal);
            foreach ((string id, object element) in next) map[id] = element;
            Invoke("Replace", map);
        }

        // object? Get(string id)
        public object? Get(string id) => Invoke("Get", id);

        public void Dispose() => Invoke("Dispose");

        private object? Invoke(string name, params object[] args)
        {
            MethodInfo method = RegistryType.GetMethods(Any).FirstOrDefault(candidate =>
                    candidate.Name == name && candidate.GetParameters().Length == args.Length)
                ?? throw new XunitException($"Missing seam: UiaElementRegistry.{name}.");
            try { return method.Invoke(_instance, args); }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }
    }
}
