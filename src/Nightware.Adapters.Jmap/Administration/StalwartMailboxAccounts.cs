using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Core.Requests;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Jmap.Administration;

/// <summary>Every Stalwart account that has a mailbox: users and shared mailboxes (groups) with an address; lists have none.</summary>
internal static class StalwartMailboxAccounts
{
    internal const int PageSize = 200;
    internal const int MaxAccounts = 20000;

    public static async Task<Result<List<StalwartAccount>>> ListAsync(IStalwartManagementClient management, CancellationToken cancellationToken)
    {
        var users = new List<StalwartAccount>();
        int position = 0;
        while (position < MaxAccounts)
        {
            var request = new JmapRequestBuilder();
            var query = request.Add(StalwartMethods.AccountQuery, new StalwartQueryRequest<AccountFilter> { Position = position, Limit = PageSize });
            var get = request.Add(StalwartMethods.AccountGet, new StalwartGetRequest { Properties = ["@type", "name", "emailAddress"] }, query.Ref("ids", JmapPaths.Ids));
            Result<JmapResponse> response = await management.SendAsync(request, cancellationToken).ConfigureAwait(false);
            Result<(int Count, int? Limit, IReadOnlyList<StalwartAccount> List)> page =
                response.Bind(r => r.Get(query).Bind(q => r.Get(get).Map(g => (q.Ids.Count, q.Limit, g.List))));
            if (!page.IsSuccess)
            {
                return page.Error;
            }

            users.AddRange(page.Value.List.Where(static a => a.Type is "User" or "Group" && !string.IsNullOrEmpty(a.EmailAddress)));
            if (page.Value.Count == 0 || page.Value.Count < (page.Value.Limit ?? PageSize))
            {
                break;
            }

            position += page.Value.Count;
        }

        return users;
    }
}
