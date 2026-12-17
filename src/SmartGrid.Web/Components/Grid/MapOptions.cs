using System.Globalization;
using SmartGrid.Core;

namespace SmartGrid.Web.Components.Grid;

/// <summary>
/// Streets under the network on the map. Off unless it is set: the browser asks the tile server for every tile and so tells it
/// where the network is, and the servers of a utility often have no internet. A utility can run a tile server of its own.
/// </summary>
/// <param name="Tiles">Address of a tile with {z}, {x} and {y} in it, as tile servers write it. Empty for none.</param>
/// <param name="Attribution">What the tile server asks to be written on the map, for example its copyright.</param>
public sealed record MapOptions(string? Tiles, string? Attribution)
{
    public bool HasTiles => Tiles is not null;

    public static MapOptions Read(IConfiguration configuration)
    {
        var tiles = configuration["Map:Tiles"]?.Trim();
        // Only an address of a web server, with the three places for the tile.
        var valid = tiles is { Length: > 0 } && Uri.TryCreate(tiles.Replace("{", "").Replace("}", ""), UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http" && new[] { "{z}", "{x}", "{y}" }.All(tiles.Contains);
        return new(valid ? tiles : null, configuration["Map:Attribution"]?.Trim());
    }

    public string Tile(MapTile t) => Tiles!.Replace("{z}", t.Zoom.ToString(CultureInfo.InvariantCulture))
        .Replace("{x}", t.X.ToString(CultureInfo.InvariantCulture)).Replace("{y}", t.Y.ToString(CultureInfo.InvariantCulture));
}
