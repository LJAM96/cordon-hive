using System.DirectoryServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace Hive.App.Services;

/// <summary>An enabled person account in the CCU domain, as read from Active Directory.</summary>
public sealed record DirectoryAccount(
    string Sid,
    string AccountName,
    string DisplayName,
    string? Description,
    DateTime? LastLogon,
    IReadOnlySet<string> MemberOfSids);

/// <summary>
/// Reads the CCU directory with the signed-in Windows user's own credentials (any domain user may read it), so the
/// Users page can list everyone before they have ever opened Hive. Read-only; nothing is changed in AD.
/// </summary>
[SupportedOSPlatform("windows")]
public static class CcuDirectory
{
    private const string EnabledPeople =
        "(&(objectCategory=person)(objectClass=user)(!(userAccountControl:1.2.840.113556.1.4.803:=2)))";

    /// <summary>
    /// Every enabled person account, with which of <paramref name="groupSids"/> each belongs to (nested groups
    /// included; a SID in the list that is a user rather than a group matches that user).
    /// </summary>
    public static Task<IReadOnlyList<DirectoryAccount>> ListAsync(IReadOnlyCollection<string> groupSids) =>
        Task.Run<IReadOnlyList<DirectoryAccount>>(() =>
        {
            var membership = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var groupSid in groupSids.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var memberSid in MembersOf(groupSid))
                {
                    if (!membership.TryGetValue(memberSid, out var set))
                    {
                        membership[memberSid] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }

                    set.Add(groupSid);
                }
            }

            using var searcher = new DirectorySearcher(EnabledPeople) { PageSize = 1000 };
            searcher.PropertiesToLoad.AddRange(["samaccountname", "displayname", "objectsid", "lastlogontimestamp", "description"]);
            using var results = searcher.FindAll();
            var accounts = new List<DirectoryAccount>();
            foreach (SearchResult result in results)
            {
                if (SidOf(result) is not { } sid)
                {
                    continue;
                }

                var account = Text(result, "samaccountname") ?? sid;
                long? lastLogon = result.Properties["lastlogontimestamp"] is { Count: > 0 } ll ? Convert.ToInt64(ll[0]) : null;
                accounts.Add(new DirectoryAccount(
                    sid,
                    account,
                    Text(result, "displayname") ?? account,
                    Text(result, "description"),
                    lastLogon is > 0 ? DateTime.FromFileTime(lastLogon.Value) : null,
                    membership.TryGetValue(sid, out var groups) ? groups : new HashSet<string>()));
            }

            return accounts;
        });

    private static string[] MembersOf(string sid)
    {
        DirectoryEntry entry;
        try
        {
            entry = new DirectoryEntry($"LDAP://<SID={sid}>");
            _ = entry.NativeGuid; // binds, so a SID that isn't in the directory throws here
        }
        catch (Exception)
        {
            return [];
        }

        using (entry)
        {
            var classes = entry.Properties["objectClass"].Cast<object>().Select(c => c.ToString()).ToArray();
            if (!classes.Contains("group", StringComparer.OrdinalIgnoreCase))
            {
                return [sid];
            }

            var dn = entry.Properties["distinguishedName"].Value?.ToString();
            if (string.IsNullOrEmpty(dn))
            {
                return [];
            }

            // LDAP_MATCHING_RULE_IN_CHAIN: members of nested groups count too.
            using var searcher = new DirectorySearcher(
                $"(&(objectCategory=person)(objectClass=user)(memberOf:1.2.840.113556.1.4.1941:={EscapeFilter(dn)}))")
            {
                PageSize = 1000
            };
            searcher.PropertiesToLoad.Add("objectsid");
            using var results = searcher.FindAll();
            var sids = new List<string>();
            foreach (SearchResult result in results)
            {
                if (SidOf(result) is { } member)
                {
                    sids.Add(member);
                }
            }

            return sids.ToArray();
        }
    }

    private static string? SidOf(SearchResult result) =>
        result.Properties["objectsid"] is { Count: > 0 } values && values[0] is byte[] bytes
            ? new SecurityIdentifier(bytes, 0).Value
            : null;

    private static string? Text(SearchResult result, string name) =>
        result.Properties[name] is { Count: > 0 } values && values[0]?.ToString() is { Length: > 0 } text ? text.Trim() : null;

    private static string EscapeFilter(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(ch switch
            {
                '\\' => @"\5c",
                '*' => @"\2a",
                '(' => @"\28",
                ')' => @"\29",
                '\0' => @"\00",
                _ => ch.ToString()
            });
        }

        return builder.ToString();
    }
}
