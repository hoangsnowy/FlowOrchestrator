using System.Collections;
using System.Net;

namespace FlowOrchestrator.Dashboard.Webhooks.Network;

/// <summary>The IP allow and deny lists of one webhook trigger.</summary>
/// <remarks>
/// A list that cannot be read is a <see cref="Problem"/>, never "no list": a misspelled preset used to admit everybody.
/// Such a trigger is refused at startup, and its deliveries are refused on a host that has not seen it then.
/// </remarks>
internal sealed class WebhookIpRules
{
    private const string AllowList = "webhookIpAllowList";
    private const string AllowPreset = "webhookIpAllowListPreset";
    private const string AllowPresets = "webhookIpAllowListPresets";
    private const string DenyList = "webhookIpDenyList";

    /// <summary>Reason recorded for a delivery to a trigger whose lists cannot be read.</summary>
    internal const string InvalidReason = "ip_rules_invalid";

    private static readonly WebhookIpRules None = new(allow: null, deny: null, problem: null);

    private readonly CidrMatcher? _allow;
    private readonly CidrMatcher? _deny;

    private WebhookIpRules(CidrMatcher? allow, CidrMatcher? deny, string? problem)
    {
        _allow = allow;
        _deny = deny;
        Problem = problem;
    }

    /// <summary>What is wrong with the lists, as the end of a sentence that starts with the trigger; <see langword="null"/> when they can be read.</summary>
    public string? Problem { get; }

    /// <summary>The first input with a list that a trigger sets, or <see langword="null"/>.</summary>
    /// <param name="inputs">What <see cref="WebhookTriggerInputs.Read"/> returned.</param>
    /// <returns>The name of the input.</returns>
    public static string? FindInput(IReadOnlyDictionary<string, object?> inputs)
        => ((string[])[AllowList, AllowPreset, AllowPresets, DenyList]).FirstOrDefault(inputs.ContainsKey);

    /// <summary>Reads the lists of a trigger.</summary>
    /// <param name="inputs">What <see cref="WebhookTriggerInputs.Read"/> returned.</param>
    /// <returns>The rules. Allocation-free for a trigger without lists; otherwise O(entries).</returns>
    public static WebhookIpRules Read(IReadOnlyDictionary<string, object?> inputs)
    {
        var hasAllowList = inputs.ContainsKey(AllowList) || inputs.ContainsKey(AllowPreset) || inputs.ContainsKey(AllowPresets);
        if (!hasAllowList && !inputs.ContainsKey(DenyList))
        {
            return None;
        }

        var problems = new List<string>();
        var allow = ReadEntries(inputs, AllowList, problems);
        foreach (var input in (string[])[AllowPreset, AllowPresets])
        {
            foreach (var name in ReadTexts(inputs, input, problems))
            {
                if (KnownPublisherCidrs.TryGet(name) is { } preset)
                {
                    allow.AddRange(preset);
                }
                else
                {
                    problems.Add($"names the unknown preset '{name}' in {input}; the presets are {string.Join(", ", KnownPublisherCidrs.All)}");
                }
            }
        }

        // An empty list may come from a missing setting, and does not say whether it means everybody or nobody.
        if (hasAllowList && allow.Count == 0 && problems.Count == 0)
        {
            var set = ((string[])[AllowList, AllowPreset, AllowPresets]).Where(inputs.ContainsKey);
            problems.Add($"sets {string.Join(" and ", set)} without an address. Is the setting that it is read from missing? Leave the input out if every address may call this webhook");
        }

        var deny = ReadEntries(inputs, DenyList, problems);
        return problems.Count > 0
            ? new WebhookIpRules(allow: null, deny: null, string.Join("; it also ", problems))
            : new WebhookIpRules(hasAllowList ? new CidrMatcher(allow) : null, deny.Count > 0 ? new CidrMatcher(deny) : null, problem: null);
    }

    /// <summary>Applies the lists to a caller.</summary>
    /// <param name="client">The caller's address; <see langword="null"/> when it is not known, which no allow list admits.</param>
    /// <returns>The reason to refuse the caller, or <see langword="null"/>.</returns>
    public string? Refuses(IPAddress? client)
        => Problem is not null ? InvalidReason
            : _allow?.Matches(client) == false ? "allowlist_miss"
            : _deny?.Matches(client) == true ? "denylist_hit"
            : null;

    private static List<string> ReadEntries(IReadOnlyDictionary<string, object?> inputs, string name, List<string> problems)
    {
        var entries = ReadTexts(inputs, name, problems);
        foreach (var entry in entries.Where(entry => !CidrMatcher.IsValid(entry)))
        {
            problems.Add($"has the entry '{entry}' in {name}, which is not an address with all its parts, a CIDR block, a range or a wildcard");
        }

        return entries;
    }

    /// <summary>The entries of a list that is written as one comma-delimited text or as a collection; blank ones are left out.</summary>
    private static List<string> ReadTexts(IReadOnlyDictionary<string, object?> inputs, string name, List<string> problems)
    {
        var texts = new List<string>();
        switch (inputs.GetValueOrDefault(name))
        {
            case null:
                break;
            case string text:
                texts.AddRange(text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                break;
            case IEnumerable values:
                foreach (var value in values)
                {
                    if (value is not (null or string))
                    {
                        problems.Add($"has a value in {name} that is not a text");
                    }
                    else if (!string.IsNullOrWhiteSpace((string?)value))
                    {
                        texts.Add(((string)value).Trim());
                    }
                }

                break;
            default:
                problems.Add($"sets {name} to a value that is neither a text nor a list of texts");
                break;
        }

        return texts;
    }
}
