using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Arcade;

public enum ArcadeImageKind
{
    /// <summary>96x96 profile picture (<c>ppost.asp</c>).</summary>
    Portrait,

    /// <summary>20x16 chat icon (<c>ippost.asp</c>).</summary>
    Icon,
}

/// <summary>
/// Players' uploaded portraits and chat icons. Arcade fetches them from
/// <c>/software/imglib/{portraits|icons}/user/&lt;pid/10^6&gt;/&lt;pid/10^3%1000&gt;/&lt;pid%1000&gt;/&lt;picture&gt;</c>.
/// The picture number in the file name is only there to bust caches, so we serve the latest
/// upload no matter which one it asks for.
/// </summary>
public sealed class ArcadeImages(IOptions<ArcadeOptions> options, ILogger<ArcadeImages>? logger = null)
{
    private readonly ArcadeOptions _options = options.Value;
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    private string Directory(ArcadeImageKind kind) =>
        Path.Combine(_options.DataPath, "images", kind == ArcadeImageKind.Portrait ? "portraits" : "icons");

    private string FilePath(ArcadeImageKind kind, int profileId) =>
        Path.Combine(Directory(kind), profileId.ToString(CultureInfo.InvariantCulture));

    /// <summary>The image's content type from its first bytes. <c>null</c> if it isn't an image.</summary>
    public static string? ContentType(ReadOnlySpan<byte> data) => data switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => "image/png",
        [(byte)'G', (byte)'I', (byte)'F', (byte)'8', ..] => "image/gif",
        [(byte)'B', (byte)'M', ..] => "image/bmp",
        _ => null,
    };

    public bool Save(ArcadeImageKind kind, int profileId, byte[] data)
    {
        if (string.IsNullOrEmpty(_options.DataPath) || data.Length == 0 || data.Length > _options.MaxImageBytes || ContentType(data) is null)
            return false;

        try
        {
            System.IO.Directory.CreateDirectory(Directory(kind));
            var path = FilePath(kind, profileId);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, data);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Can't save {Kind} for profile {Profile}", kind, profileId);
            return false;
        }
    }

    public byte[]? Load(ArcadeImageKind kind, int profileId)
    {
        if (string.IsNullOrEmpty(_options.DataPath))
            return null;

        var path = FilePath(kind, profileId);

        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses <c>{portraits|icons}/user/a/b/c/file</c> (the part of the path after
    /// <c>/software/imglib/</c>) into the image it names.
    /// </summary>
    public static bool TryParsePath(string path, out ArcadeImageKind kind, out int profileId)
    {
        kind = default;
        profileId = 0;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length != 6 || !parts[1].Equals("user", StringComparison.OrdinalIgnoreCase))
            return false;

        if (parts[0].Equals("portraits", StringComparison.OrdinalIgnoreCase))
            kind = ArcadeImageKind.Portrait;
        else if (parts[0].Equals("icons", StringComparison.OrdinalIgnoreCase))
            kind = ArcadeImageKind.Icon;
        else
            return false;

        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var millions) ||
            !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var thousands) ||
            !int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var units) ||
            thousands >= 1000 || units >= 1000 || millions > 2146)
            return false;

        profileId = millions * 1_000_000 + thousands * 1000 + units;
        return true;
    }
}
