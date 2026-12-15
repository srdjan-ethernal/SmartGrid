using System.Text.RegularExpressions;

namespace SmartGrid.Web.Regions;

/// <summary>Changes that are not operations in the network, such as signing in, are written down here.</summary>
public interface IAuditLog
{
    void Audit(string user, string text);
}

/// <summary>
/// What this process is: the node of one region, the only one that controls its network, or the centre, which keeps
/// the users and sees all regions, but has no network and so cannot give a command. Without any settings it is a node
/// for a distribution that is not divided.
/// </summary>
public sealed partial record NodeOptions
{
    public bool IsCenter { get; private init; }
    public string Code { get; private init; } = "";
    public string Name { get; private init; } = "";
    /// <summary>Null when the region works on its own.</summary>
    public Uri? Center { get; private init; }
    public string Key { get; private init; } = "";

    [GeneratedRegex("^[A-Z0-9]{2,10}$")] public static partial Regex CodePattern();

    /// <summary>Wrong settings stop the start, because a region under a wrong name would be worse.</summary>
    public static NodeOptions Read(IConfiguration configuration)
    {
        var role = configuration["Node:Role"] ?? "";
        if (role is "Center") return new() { IsCenter = true, Name = "Centar" };
        if (role is not ("" or "Region")) throw new InvalidOperationException("Node:Role must be Region or Center.");
        var (code, name, center, key) = (configuration["Region:Code"] ?? "", configuration["Region:Name"] ?? "", configuration["Region:Center"] ?? "", configuration["Region:Key"] ?? "");
        if (code == "")
            return center == "" && key == "" ? new() : throw new InvalidOperationException("Region:Code is needed for work with a centre.");
        if (!CodePattern().IsMatch(code)) throw new InvalidOperationException("Region:Code must have 2 to 10 capital letters or digits.");
        Uri? address = null;
        if (center != "")
        {
            if (!Uri.TryCreate(center, UriKind.Absolute, out address) || address.Scheme is not ("https" or "http"))
                throw new InvalidOperationException("Region:Center is not an address.");
            // Password hashes travel here.
            if (address.Scheme == "http" && !address.IsLoopback) throw new InvalidOperationException("The connection with the centre must use https.");
            if (key == "") throw new InvalidOperationException("Region:Key is needed for work with a centre.");
        }
        return new() { Code = code, Name = name == "" ? code : name, Center = address, Key = key };
    }

    /// <summary>Browsers do not tell apart servers on the same computer, so every node needs its own cookie.</summary>
    public string Suffix => IsCenter ? "-Centar" : Code == "" ? "" : "-" + Code;
}
