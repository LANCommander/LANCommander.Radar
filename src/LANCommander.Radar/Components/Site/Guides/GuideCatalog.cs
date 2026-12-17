using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Components.Site.Guides;

/// <summary>How much of a guide has been tried against a node with the real game.</summary>
public enum GuideStatus
{
    /// <summary>Done end to end with the real game.</summary>
    Tested,

    /// <summary>Parts tested (the protocol, the strings in the executable), not the whole setup.</summary>
    Partly,

    /// <summary>From the game's settings, source or documentation; not yet tried.</summary>
    Untested,
}

/// <param name="Slug">The guide's path under <c>/guides/</c>.</param>
/// <param name="Method">How the game is pointed at a node: "Settings", "Patch", "Hosts file"...</param>
public sealed record GuideInfo(string Slug, string Title, string Summary, string Method, GuideStatus Status);

/// <summary>The guides, in the order the index and sidebar show them. Each has a page at <c>/guides/{Slug}</c>.</summary>
public static class GuideCatalog
{
    /// <summary>Built on each read: the titles and summaries are in the request's language.</summary>
    public static IReadOnlyList<GuideInfo> All =>
    [
        new("gamespy", SiteStrings.Guide_GameSpy_Title, SiteStrings.Guide_GameSpy_Summary, SiteStrings.Guide_Method_Patch, GuideStatus.Partly),
        new("hosts-file", SiteStrings.Guide_HostsFile_Title, SiteStrings.Guide_HostsFile_Summary, SiteStrings.Guide_Method_HostsFile, GuideStatus.Partly),
        new("battlefield-1942", SiteStrings.Guide_Battlefield1942_Title, SiteStrings.Guide_Battlefield1942_Summary, SiteStrings.Guide_Method_PatchOrHostsFile, GuideStatus.Partly),
        new("call-of-duty", SiteStrings.Guide_CallOfDuty_Title, SiteStrings.Guide_CallOfDuty_Summary, SiteStrings.Guide_Method_Patch, GuideStatus.Partly),
        new("unreal-tournament", SiteStrings.Guide_UnrealTournament_Title, SiteStrings.Guide_UnrealTournament_Summary, SiteStrings.Guide_Method_Settings, GuideStatus.Untested),
        new("ut2004", SiteStrings.Guide_Ut2004_Title, SiteStrings.Guide_Ut2004_Summary, SiteStrings.Guide_Method_Settings, GuideStatus.Partly),
        new("quake3", SiteStrings.Guide_Quake3_Title, SiteStrings.Guide_Quake3_Summary, SiteStrings.Guide_Method_SettingsOrPatch, GuideStatus.Partly),
        new("doom3-quake4", SiteStrings.Guide_IdTech4_Title, SiteStrings.Guide_IdTech4_Summary, SiteStrings.Guide_Method_SettingsAndPatch, GuideStatus.Partly),
        new("half-life", SiteStrings.Guide_HalfLife_Title, SiteStrings.Guide_HalfLife_Summary, SiteStrings.Guide_Method_Settings, GuideStatus.Untested),
        new("cube2", SiteStrings.Guide_Cube2_Title, SiteStrings.Guide_Cube2_Summary, SiteStrings.Guide_Method_Settings, GuideStatus.Untested),
        new("doom-ports", SiteStrings.Guide_DoomPorts_Title, SiteStrings.Guide_DoomPorts_Summary, SiteStrings.Guide_Method_Settings, GuideStatus.Untested),
        new("openrct2", SiteStrings.Guide_OpenRCT2_Title, SiteStrings.Guide_OpenRCT2_Summary, SiteStrings.Guide_Method_Settings, GuideStatus.Tested),
        new("tes3mp", SiteStrings.Guide_Tes3mp_Title, SiteStrings.Guide_Tes3mp_Summary, SiteStrings.Guide_Method_Settings, GuideStatus.Tested),
        new("red-faction", SiteStrings.Guide_RedFaction_Title, SiteStrings.Guide_RedFaction_Summary, SiteStrings.Guide_Method_Settings, GuideStatus.Partly),
        new("mta", SiteStrings.Guide_Mta_Title, SiteStrings.Guide_Mta_Summary, SiteStrings.Guide_Method_SettingsAndPatch, GuideStatus.Partly),
        new("warband", SiteStrings.Guide_Warband_Title, SiteStrings.Guide_Warband_Summary, SiteStrings.Guide_Method_PatchOrHostsFile, GuideStatus.Partly),
        new("tribes", SiteStrings.Guide_Tribes_Title, SiteStrings.Guide_Tribes_Summary, SiteStrings.Guide_Method_SettingsOrHostsFile, GuideStatus.Partly),
    ];

    public static GuideInfo Get(string slug) => All.First(g => g.Slug == slug);

    public static string StatusLabel(GuideStatus status) => status switch
    {
        GuideStatus.Tested => SiteStrings.Guide_Status_Tested,
        GuideStatus.Partly => SiteStrings.Guide_Status_Partly,
        _ => SiteStrings.Guide_Status_Untested,
    };

    public static string StatusClass(GuideStatus status) => status switch
    {
        GuideStatus.Tested => "verified",
        GuideStatus.Untested => "untested",
        _ => "",
    };
}

/// <summary>What every guide needs: the node's hostnames and address, for the examples.</summary>
public abstract class GuideBase : ComponentBase
{
    private static readonly Lock CacheLock = new();
    private static (string Host, string? Address, DateTimeOffset At)? _resolved;

    [Inject] protected IOptions<SiteOptions> Site { get; set; } = default!;
    [Inject] protected NavigationManager Navigation { get; set; } = default!;

    /// <summary>For settings that name a master: <c>master.&lt;domain&gt;</c>, or the address the page was opened with.</summary>
    protected string Master => SiteHosts.Master(Site.Value, Navigation);

    /// <summary>The domain patched games use, or a placeholder.</summary>
    protected string Domain => SiteHosts.Domain(Site.Value);

    protected bool HasDomain => Site.Value.PatchDomain is not null;

    protected override void OnInitialized()
    {
        if (!Site.Value.Tools)
            Navigation.NavigateTo("/admin");
    }

    /// <summary>The node's IPv4 address, for hosts files: <see cref="Master"/> resolved (cached for 10 minutes), or a placeholder.</summary>
    protected string NodeAddress
    {
        get
        {
            var host = Master;

            if (IPAddress.TryParse(host, out var literal))
                return literal.ToString();

            lock (CacheLock)
            {
                if (_resolved is { } cached && cached.Host == host && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(10))
                    return cached.Address ?? SiteStrings.Guide_NodeAddressPlaceholder;
            }

            string? address;

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                address = Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, timeout.Token).GetAwaiter().GetResult()
                    .FirstOrDefault(a => !IPAddress.IsLoopback(a))?.ToString();
            }
            catch (Exception)
            {
                address = null;
            }

            lock (CacheLock)
                _resolved = (host, address, DateTimeOffset.UtcNow);

            return address ?? SiteStrings.Guide_NodeAddressPlaceholder;
        }
    }
}
