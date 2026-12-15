using LANCommander.Radar.Core;

namespace LANCommander.Radar.UI.Components;

/// <param name="Upstream">The upstream to edit; a blank one to add. Not changed by the dialog.</param>
/// <param name="OtherNames">Names of the other upstreams, which this one can't take.</param>
public sealed record UpstreamEditorOptions(UpstreamDefinition Upstream, IReadOnlyCollection<string> OtherNames);
