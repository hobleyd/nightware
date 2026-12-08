using System.Text.Json.Nodes;

using Nightware.Adapters.Jmap.Administration;
using Nightware.Adapters.Jmap.Tests.Support;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Jmap.Tests.Administration;

public sealed class StalwartBlockedSendersTests : IAsyncDisposable
{
    private readonly StalwartManagementTestHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IBlockedSenders Blocked => _host.Get<IBlockedSenders>();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    /// <summary>The keys as v1.1.0 lists them, plus one of another namespace the filter should not have let through.</summary>
    private void Keys(params (string Id, string Key)[] keys)
    {
        string list = string.Join(',', keys.Select(static k => $$"""{"id":"{{k.Id}}","namespace":"spam-block","key":"{{k.Key}}"}""")
            .Append("""{"id":"t1","namespace":"trusted-domains","key":"bank.example"}"""));
        _host.Stub("x:MemoryLookupKey/query", $$"""
            [["x:MemoryLookupKey/query",{"ids":[]},"c0"],["x:MemoryLookupKey/get",{"accountId":"e","list":[{{list}}],"notFound":[]},"c1"]]
            """);
    }

    [Fact]
    public void Is_registered_as_the_port() => Blocked.ShouldBeOfType<StalwartBlockedSenders>();

    [Fact]
    public async Task A_domain_and_its_glob_list_as_one_block()
    {
        Keys(("k1", "bad.example"), ("k2", "*.bad.example"), ("k3", "worse.example"));

        (await Blocked.ListAsync(Ct)).Value.ShouldBe([new BlockedSender("bad.example"), new BlockedSender("worse.example")]);
        _host.Calls("x:MemoryLookupKey/query").ShouldHaveSingleItem()[1]!["filter"]!["namespace"]!.GetValue<string>().ShouldBe("spam-block");
    }

    [Fact]
    public async Task Blocking_adds_the_missing_keys_and_reloads_the_lookup_stores_in_the_same_request()
    {
        Keys(("k1", "bad.example"));
        _host.Stub("x:MemoryLookupKey/set", """[["x:MemoryLookupKey/set",{"created":{"s":{"id":"k2"}}},"c0"],["x:Action/set",{"created":{"r":{"id":"r1"}}},"c1"]]""");

        (await Blocked.BlockAsync("bad.example", Ct)).IsSuccess.ShouldBeTrue();

        JsonArray call = _host.Calls("x:MemoryLookupKey/set").ShouldHaveSingleItem();
        call[1]!["create"]!.ToJsonString().ShouldBe("""{"s":{"namespace":"spam-block","key":"*.bad.example","isGlobPattern":true}}""");
        _host.Calls("x:Action/set").ShouldHaveSingleItem()[1]!["create"]!["r"]!["@type"]!.GetValue<string>().ShouldBe("ReloadLookupStores");
    }

    [Fact]
    public async Task Blocking_what_is_already_blocked_changes_nothing()
    {
        Keys(("k1", "bad.example"), ("k2", "*.bad.example"));

        (await Blocked.BlockAsync("bad.example", Ct)).IsSuccess.ShouldBeTrue();
        _host.Calls("x:MemoryLookupKey/set").ShouldBeEmpty();
    }

    [Fact]
    public async Task Unblocking_destroys_both_keys_and_an_unknown_domain_is_not_found()
    {
        Keys(("k1", "bad.example"), ("k2", "*.bad.example"), ("k3", "worse.example"));
        _host.Stub("x:MemoryLookupKey/set", """[["x:MemoryLookupKey/set",{"destroyed":["k1","k2"]},"c0"],["x:Action/set",{"created":{"r":{"id":"r1"}}},"c1"]]""");

        (await Blocked.UnblockAsync("bad.example", Ct)).IsSuccess.ShouldBeTrue();
        _host.Calls("x:MemoryLookupKey/set").ShouldHaveSingleItem()[1]!["destroy"]!.AsArray().Select(static i => i!.GetValue<string>()).ShouldBe(["k1", "k2"]);

        (await Blocked.UnblockAsync("good.example", Ct)).Error!.Kind.ShouldBe(ErrorKind.NotFound);
    }

    [Fact]
    public async Task A_refused_key_or_reload_is_an_error()
    {
        Keys();
        _host.Stub("x:MemoryLookupKey/set", """[["x:MemoryLookupKey/set",{"notCreated":{"d":{"type":"forbidden"}}},"c0"],["x:Action/set",{"created":{"r":{"id":"r1"}}},"c1"]]""");
        (await Blocked.BlockAsync("bad.example", Ct)).IsSuccess.ShouldBeFalse();

        _host.Stub("x:MemoryLookupKey/set", """[["x:MemoryLookupKey/set",{"created":{"d":{"id":"k1"},"s":{"id":"k2"}}},"c0"],["x:Action/set",{"notCreated":{"r":{"type":"forbidden"}}},"c1"]]""", priority: 1);
        (await Blocked.BlockAsync("bad.example", Ct)).IsSuccess.ShouldBeFalse();
    }
}
