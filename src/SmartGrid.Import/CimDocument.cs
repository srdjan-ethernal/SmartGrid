using System.Globalization;
using System.IO.Compression;
using System.Xml;

namespace SmartGrid.Import;

/// <summary>One object of a CIM file. Parts of the same object may come from several files, for example from EQ and SSH.</summary>
internal sealed class CimObject(string id, string type)
{
    private readonly List<(string Name, string Value)> _values = [];

    public string Id => id;
    public string Type { get; set; } = type;

    public void Add(string name, string value)
    {
        if (!_values.Contains((name, value))) _values.Add((name, value));
    }

    /// <summary>Value of the first of these properties that the object has.</summary>
    public string? Text(params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
            foreach (var v in _values)
                if (v.Name == name) return v.Value;
        return null;
    }

    public IEnumerable<string> All(string name) => _values.Where(v => v.Name == name).Select(v => v.Value);

    public double? Number(params ReadOnlySpan<string> names) =>
        double.TryParse(Text(names), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    public bool? Flag(params ReadOnlySpan<string> names) => Text(names)?.ToLowerInvariant() switch { "true" or "1" => true, "false" or "0" => false, _ => null };

    public string? Name => Text("IdentifiedObject.name") is { Length: > 0 } name ? name : null;
    public string? Description => Text("IdentifiedObject.description") is { Length: > 0 } text ? text : null;
}

/// <summary>
/// All objects of one or more CIM RDF/XML files (IEC 61970-552). Versions of CIM differ in the namespace, and tools add their own,
/// so objects and properties are recognised by their local names.
/// </summary>
internal sealed class CimDocument
{
    public const long MaxUnpacked = 1L << 30;
    private const string Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

    private readonly Dictionary<string, CimObject> _objects = [];
    private ILookup<string, CimObject>? _byType;
    private long _read;

    /// <summary>Profiles named in the headers of the files.</summary>
    public HashSet<string> Profiles { get; } = [];
    public string? Version { get; private set; }

    public IEnumerable<CimObject> Objects => _objects.Values;
    public int Count => _objects.Count;

    public CimObject? this[string? id] => id is not null && _objects.TryGetValue(id, out var o) ? o : null;
    public IEnumerable<CimObject> OfType(string type) => (_byType ??= _objects.Values.ToLookup(o => o.Type))[type];
    public IEnumerable<CimObject> OfTypes(params string[] types) => types.SelectMany(OfType);

    /// <summary>Reads the files, also from inside of zip archives. Returns null when something in them cannot be used.</summary>
    public static CimDocument? Read(IReadOnlyList<(string Name, Stream Content)> files, List<ImportMessage> messages)
    {
        var document = new CimDocument();
        foreach (var (name, content) in files)
        {
            try
            {
                if (IsArchive(content)) document.ReadArchive(content);
                else document.ReadXml(content);
            }
            catch (InvalidDataException ex)
            {
                messages.Add(new(MessageLevel.Error, name, ex.Message));
            }
            catch (XmlException ex)
            {
                messages.Add(new(MessageLevel.Error, name, L($"Datoteka nije ispravan XML (red {ex.LineNumber}).")));
            }
        }
        if (messages.Count == 0 && document.Version is null) messages.Add(new(MessageLevel.Error, L("Datoteka"), L("U datoteci nema CIM podataka.")));
        return messages.Count > 0 ? null : document;
    }

    private static bool IsArchive(Stream content)
    {
        Span<byte> start = stackalloc byte[2];
        var read = content.ReadAtLeast(start, 2, throwOnEndOfStream: false);
        content.Position = 0;
        return read == 2 && start[0] == 'P' && start[1] == 'K';
    }

    private void ReadArchive(Stream content)
    {
        using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
        var entries = archive.Entries.Where(e => Path.GetExtension(e.Name).ToLowerInvariant() is ".xml" or ".rdf").ToList();
        if (entries.Count == 0) throw new InvalidDataException(L("U arhivi nema datoteka .xml ili .rdf."));
        foreach (var entry in entries)
        {
            using var stream = entry.Open();
            ReadXml(stream);
        }
    }

    private void ReadXml(Stream content)
    {
        using var counted = new CountingStream(content, n =>
        {
            // A small archive can unpack into something that would take all the memory.
            if ((_read += n) > MaxUnpacked) throw new InvalidDataException(L("Datoteke su raspakovane veće od 1 GB."));
        });
        using var xml = XmlReader.Create(counted, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreWhitespace = true, IgnoreProcessingInstructions = true,
        });
        xml.MoveToContent();
        if (xml.LocalName != "RDF" || xml.NamespaceURI != Rdf) throw new InvalidDataException(L("Datoteka nije CIM RDF/XML."));
        if (xml.IsEmptyElement) return;
        xml.Read();
        while (xml.NodeType != XmlNodeType.EndElement && !xml.EOF)
        {
            if (xml.NodeType != XmlNodeType.Element) { xml.Read(); continue; }
            if (xml.LocalName == "DifferenceModel") throw new InvalidDataException(L("Datoteka sadrži samo razlike između dva modela. Potreban je ceo model."));
            ReadObject(xml);
        }
    }

    private void ReadObject(XmlReader xml)
    {
        var type = xml.LocalName;
        var defines = xml.GetAttribute("ID", Rdf) is not null;
        var id = xml.GetAttribute("ID", Rdf) ?? xml.GetAttribute("about", Rdf);
        if (id is null) { xml.Skip(); return; }
        if (xml.NamespaceURI.Contains("TC57", StringComparison.OrdinalIgnoreCase) && !xml.NamespaceURI.Contains("ModelDescription")) Version ??= xml.NamespaceURI;
        id = Identifier(id);
        // A file that only adds values (rdf:about) may call the object by a more general class than the one that defines it.
        if (!_objects.TryGetValue(id, out var item)) _objects.Add(id, item = new CimObject(id, type));
        else if (defines) item.Type = type;
        if (xml.IsEmptyElement) { xml.Read(); return; }
        xml.Read();
        while (xml.NodeType != XmlNodeType.EndElement && !xml.EOF)
        {
            if (xml.NodeType != XmlNodeType.Element) { xml.Read(); continue; }
            var name = string.Intern(xml.LocalName);
            if (xml.GetAttribute("resource", Rdf) is { } target)
            {
                item.Add(name, Identifier(target));
                xml.Skip();
            }
            else
            {
                var inner = xml.IsEmptyElement ? "" : Content(xml);
                if (inner.Length > 0) item.Add(name, inner);
                xml.Read();
            }
        }
        xml.Read();
        if (type == "FullModel") foreach (var p in item.All("Model.profile")) Profiles.Add(p);
    }

    /// <summary>Text of a property, leaving the reader at its end. Compound values have elements inside and are not needed.</summary>
    private static string Content(XmlReader xml)
    {
        var (depth, text) = (xml.Depth, "");
        while (xml.Read() && xml.Depth > depth)
            if (xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA && xml.Depth == depth + 1) text += xml.Value;
        return text.Trim();
    }

    /// <summary>
    /// The same object may be _guid, #_guid and urn:uuid:guid in different files. A value from an enumeration is a link to the schema, and
    /// only what follows the last # is its name.
    /// </summary>
    private static string Identifier(string text)
    {
        var id = text[(text.LastIndexOf('#') + 1)..];
        if (id.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase)) id = id[9..];
        return id.Length == 37 && id[0] == '_' && Guid.TryParse(id.AsSpan(1), out _) ? id[1..] : id;
    }

    private sealed class CountingStream(Stream inner, Action<int> count) : Stream
    {
        public override int Read(byte[] buffer, int offset, int size) => Counted(inner.Read(buffer, offset, size));
        public override int Read(Span<byte> buffer) => Counted(inner.Read(buffer));
        private int Counted(int n) { count(n); return n; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int size) => throw new NotSupportedException();
    }
}
