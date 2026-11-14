using LLMGateway.Server.Acp;

namespace LLMGateway.Tests;

public sealed class AcpPendingStoreTests
{
    private static AcpPendingToolCall Call(string id = "call-1") => new(id, "echo", """{"text":"hello"}""");

    [Fact]
    public void Partitioned_pending_state_is_not_cross_caller_accessible()
    {
        var store = new AcpPendingStore();
        var id = store.Add("caller-a", "response-a", [Call()]);
        Assert.NotNull(store.TryGet(id, "caller-a"));
        Assert.Null(store.TryGet(id, "caller-b"));
        Assert.False(store.TryMarkReady(id, "caller-b"));
        Assert.Null(store.TakeResource(id, "caller-b"));
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task Expired_pending_state_disposes_owned_resource()
    {
        var resource = new TestResource();
        var store = new AcpPendingStore(ttl: TimeSpan.FromMilliseconds(20));
        var id = store.Add("caller", "response", [Call()], resource);
        await Task.Delay(60);
        Assert.Null(store.TryGet(id, "caller"));
        await Task.Delay(20);
        Assert.True(resource.Disposed);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Capacity_and_size_limits_fail_closed()
    {
        var store = new AcpPendingStore(maxEntries: 1, maxEntryBytes: 1024);
        store.Add("caller", "one", [Call()]);
        var full = Assert.Throws<AcpApiException>(() => store.Add("caller", "two", [Call("call-2")]));
        Assert.Equal(429, full.Status);
        var large = Assert.Throws<AcpApiException>(() => new AcpPendingStore(maxEntryBytes: 16).Add("caller", "large", [Call()]));
        Assert.Equal(413, large.Status);
    }

    [Fact]
    public async Task Taking_resource_is_one_shot_and_disposes_it()
    {
        var resource = new TestResource();
        var store = new AcpPendingStore();
        var id = store.Add("caller", "response", [Call()], resource);
        var taken = store.TakeResource(id, "caller");
        Assert.Same(resource, taken);
        Assert.Null(store.TakeResource(id, "caller"));
        Assert.Equal(0, store.Count);
        await taken!.DisposeAsync();
        Assert.True(resource.Disposed);
    }

    [Fact]
    public void Ready_transition_is_partitioned_and_idempotent()
    {
        var store = new AcpPendingStore();
        var id = store.Add("caller", "response", [Call()]);
        Assert.True(store.TryMarkReady(id, "caller"));
        Assert.True(store.TryMarkReady(id, "caller"));
        Assert.Equal(AcpPendingState.ResumeReady, store.TryGet(id, "caller")!.State);
    }

    private sealed class TestResource : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
