using LANCommander.Radar.Core;

namespace LANCommander.Radar.UI.Components;

/// <summary>What <see cref="ServerDetailsDialog"/> shows: one listing as it was when the dialog opened.</summary>
/// <param name="Summary">Where the listing came from and how fresh it is, worked out by the view.</param>
/// <param name="GameLabel">The game's display name.</param>
public sealed record ServerDetails(GameServerRecord Record, IReadOnlyList<KeyValuePair<string, string>> Summary, string GameLabel);
