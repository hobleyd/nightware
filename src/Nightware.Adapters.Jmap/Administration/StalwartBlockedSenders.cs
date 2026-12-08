using System.Text.Json.Nodes;

using Nightware.Adapters.Jmap.Core.Errors;
using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Core.Requests;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Jmap.Administration;

/// <summary>
/// <see cref="IBlockedSenders"/> as keys in Stalwart's in-memory <see cref="Namespace"/> lookup, which the MAIL FROM
/// stage consults for unauthenticated senders (<c>key_exists('spam-block', sender_domain)</c>, kept by
/// <c>stalwart/configure.sh</c>). A blocked domain is two keys: the domain, and <c>*.domain</c> as a glob for its
/// subdomains. Each change is followed by <c>ReloadLookupStores</c>, without which the MTA keeps its old copy. Verified on
/// 1.1.0: a key refuses <c>MAIL FROM</c> with <c>550 5.7.1</c> from outside the stack's network, and goes with its key.
/// </summary>
internal sealed class StalwartBlockedSenders(IStalwartManagementClient client) : IBlockedSenders
{
    public const string Namespace = "spam-block";

    public async Task<Result<IReadOnlyList<BlockedSender>>> ListAsync(CancellationToken cancellationToken)
    {
        Result<IReadOnlyList<(string Id, string Key)>> keys = await KeysAsync(cancellationToken).ConfigureAwait(false);
        return keys.Map(static k => (IReadOnlyList<BlockedSender>)[.. k
            .Select(static e => e.Key.StartsWith("*.", StringComparison.Ordinal) ? e.Key[2..] : e.Key)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(static d => new BlockedSender(d))]);
    }

    public async Task<Result> BlockAsync(string domain, CancellationToken cancellationToken)
    {
        Result<IReadOnlyList<(string Id, string Key)>> keys = await KeysAsync(cancellationToken).ConfigureAwait(false);
        if (!keys.IsSuccess)
        {
            return keys.Error;
        }

        var create = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (!keys.Value.Any(k => string.Equals(k.Key, domain, StringComparison.OrdinalIgnoreCase)))
        {
            create["d"] = Key(domain, glob: false);
        }

        if (!keys.Value.Any(k => string.Equals(k.Key, "*." + domain, StringComparison.OrdinalIgnoreCase)))
        {
            create["s"] = Key("*." + domain, glob: true);
        }

        return create.Count == 0 ? Result.Success() : await ChangeAsync(new StalwartSetRequest { Create = create }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> UnblockAsync(string domain, CancellationToken cancellationToken)
    {
        Result<IReadOnlyList<(string Id, string Key)>> keys = await KeysAsync(cancellationToken).ConfigureAwait(false);
        if (!keys.IsSuccess)
        {
            return keys.Error;
        }

        var ids = keys.Value
            .Where(k => string.Equals(k.Key, domain, StringComparison.OrdinalIgnoreCase) || string.Equals(k.Key, "*." + domain, StringComparison.OrdinalIgnoreCase))
            .Select(static k => k.Id).ToList();
        return ids.Count == 0
            ? Error.NotFound($"{domain} is not blocked.")
            : await ChangeAsync(new StalwartSetRequest { Destroy = ids }, cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject Key(string key, bool glob) => new() { ["namespace"] = Namespace, ["key"] = key, ["isGlobPattern"] = glob };

    private async Task<Result<IReadOnlyList<(string Id, string Key)>>> KeysAsync(CancellationToken cancellationToken)
    {
        var request = new JmapRequestBuilder();
        var query = request.Add(StalwartMethods.MemoryLookupKeyQuery, new StalwartQueryRequest<MemoryLookupKeyFilter> { Filter = new MemoryLookupKeyFilter(Namespace), Limit = 5000 });
        var get = request.Add(StalwartMethods.MemoryLookupKeyGet, new StalwartGetRequest { Properties = ["namespace", "key"] }, query.Ref("ids", JmapPaths.Ids));
        Result<JmapResponse> response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return response.Bind(r => r.Get(get)).Map(static g => (IReadOnlyList<(string, string)>)[.. g.List
            .Where(static k => k["namespace"]?.GetValue<string>() == Namespace)
            .Select(static k => (Id: k["id"]?.GetValue<string>(), Key: k["key"]?.GetValue<string>()))
            .Where(static k => k.Id is not null && k.Key is not null)
            .Select(static k => (k.Id!, k.Key!))]);
    }

    /// <summary>The change and the reload in one request (calls run in order), so the MTA sees it at once.</summary>
    private async Task<Result> ChangeAsync(StalwartSetRequest change, CancellationToken cancellationToken)
    {
        var request = new JmapRequestBuilder();
        var set = request.Add(StalwartMethods.MemoryLookupKeySet, change);
        var reload = request.Add(StalwartMethods.ActionSet, new StalwartSetRequest
        {
            Create = new Dictionary<string, JsonObject> { ["r"] = new JsonObject { ["@type"] = "ReloadLookupStores" } },
        });
        Result<JmapResponse> response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        Result<SetResponse<StalwartCreated>> setResponse = response.Value.Get(set);
        Result changed = setResponse.IsSuccess ? setResponse.Value.AllSucceeded() : setResponse.Error;
        return changed.IsSuccess ? response.Value.Get(reload).Bind(static r => r.Created("r")).ToResult() : changed;
    }
}
