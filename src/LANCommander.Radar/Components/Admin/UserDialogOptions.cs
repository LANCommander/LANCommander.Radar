namespace LANCommander.Radar.Components.Admin;

/// <summary>What <see cref="UserDialog"/> edits: a new user when <see cref="User"/> is null, else that user's password.</summary>
public sealed record UserDialogOptions(UserInfo? User);
