using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace SmartGrid.Import;

/// <summary>Plain Word documents: headings, paragraphs, lists and tables on A4.</summary>
public sealed class WordDocument
{
    private const int PageWidth = 11906, PageHeight = 16838, Margin = 1134, TextWidth = PageWidth - 2 * Margin;
    private const string Ink = "1F2A37", Accent = "1F4E79", Line = "B8C2CC", HeaderFill = "E6EDF6";

    private readonly Body _body = new();

    public WordDocument Title(string text, string? under = null)
    {
        _body.Append(Text(text, "Title"));
        if (under is not null) _body.Append(Text(under, "Subtitle"));
        return this;
    }

    public WordDocument Heading(string text, int level = 1)
    {
        _body.Append(Text(text, $"Heading{level}"));
        return this;
    }

    public WordDocument Paragraph(string text)
    {
        _body.Append(Text(text, null));
        return this;
    }

    public WordDocument List(IEnumerable<string> items)
    {
        foreach (var item in items) _body.Append(Text(item, "ListBullet"));
        return this;
    }

    /// <param name="widths">Parts of the width of the page.</param>
    public WordDocument Table(string[] header, IEnumerable<string[]> rows, params int[] widths)
    {
        var total = widths.Sum();
        var columns = widths.Select(w => TextWidth * w / total).ToArray();
        var table = new Table(
            new TableProperties(
                new TableWidth { Width = columns.Sum().ToString(), Type = TableWidthUnitValues.Dxa },
                new TableBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 4, Color = Line }, new LeftBorder { Val = BorderValues.None },
                    new BottomBorder { Val = BorderValues.Single, Size = 4, Color = Line }, new RightBorder { Val = BorderValues.None },
                    new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = Line }, new InsideVerticalBorder { Val = BorderValues.None }),
                new TableLayout { Type = TableLayoutValues.Fixed },
                new TableCellMarginDefault(new TopMargin { Width = "50", Type = TableWidthUnitValues.Dxa }, new TableCellLeftMargin { Width = 90, Type = TableWidthValues.Dxa },
                    new BottomMargin { Width = "50", Type = TableWidthUnitValues.Dxa }, new TableCellRightMargin { Width = 90, Type = TableWidthValues.Dxa })),
            new TableGrid(columns.Select(w => new GridColumn { Width = w.ToString() })));
        table.Append(Row(header, head: true));
        foreach (var row in rows) table.Append(Row(row, head: false));
        _body.Append(table, Text("", "AfterTable"));
        return this;

        TableRow Row(string[] cells, bool head)
        {
            var row = new TableRow(new TableRowProperties(head ? [new CantSplit(), new TableHeader()] : [new CantSplit()]));
            for (var i = 0; i < columns.Length; i++)
            {
                var properties = new TableCellProperties(new TableCellWidth { Width = columns[i].ToString(), Type = TableWidthUnitValues.Dxa });
                if (head) properties.Append(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = HeaderFill });
                row.Append(new TableCell(properties, Text(i < cells.Length ? cells[i] : "", head ? "TableHead" : "TableText")));
            }
            return row;
        }
    }

    public byte[] Save()
    {
        using var stream = new MemoryStream();
        using (var file = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = file.AddMainDocumentPart();
            main.AddNewPart<StyleDefinitionsPart>().Styles = Styles();
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(new Level(new StartNumberingValue { Val = 1 }, new NumberingFormat { Val = NumberFormatValues.Bullet }, new LevelText { Val = "•" },
                    new LevelJustification { Val = LevelJustificationValues.Left }, new PreviousParagraphProperties(new Indentation { Left = "360", Hanging = "260" })) { LevelIndex = 0 }) { AbstractNumberId = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });
            var footer = main.AddNewPart<FooterPart>();
            footer.Footer = new Footer(new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Footer" }, new Justification { Val = JustificationValues.Right }),
                new SimpleField(new Run(new Text("1"))) { Instruction = " PAGE " }));
            var section = new SectionProperties(new FooterReference { Type = HeaderFooterValues.Default, Id = main.GetIdOfPart(footer) },
                new PageSize { Width = PageWidth, Height = PageHeight },
                new PageMargin { Top = Margin, Bottom = Margin, Left = Margin, Right = Margin, Header = 567, Footer = 567, Gutter = 0 });
            main.Document = new Document((Body)_body.CloneNode(true));
            main.Document.Body!.Append(section);
        }
        return stream.ToArray();
    }

    private static Paragraph Text(string text, string? style)
    {
        var paragraph = new Paragraph();
        if (style is not null) paragraph.Append(new ParagraphProperties(new ParagraphStyleId { Val = style }));
        // Text from a file that somebody else has filled in may contain characters that XML cannot hold.
        if (text != "") paragraph.Append(new Run(new Text(new string([.. text.Where(c => c >= ' ' || c == '\t')])) { Space = SpaceProcessingModeValues.Preserve }));
        return paragraph;
    }

    private static Styles Styles() => new(
        new DocDefaults(
            new RunPropertiesDefault(new RunPropertiesBaseStyle(new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", ComplexScript = "Calibri" },
                new Color { Val = Ink }, new FontSize { Val = "21" }, new Languages { Val = SmartGrid.Core.Lang.Current.Culture })),
            new ParagraphPropertiesDefault(new ParagraphPropertiesBaseStyle(new SpacingBetweenLines { After = "120", Line = "264", LineRule = LineSpacingRuleValues.Auto }))),
        Style("Normal", "Normal", 21, false, null, 0, 120, isDefault: true),
        Style("Title", "Title", 40, true, Accent, 0, 60),
        Style("Subtitle", "Subtitle", 22, false, "5B6875", 0, 240),
        Style("Heading1", "heading 1", 28, true, Accent, 320, 100, outline: 0),
        Style("Heading2", "heading 2", 23, true, Accent, 220, 80, outline: 1),
        Style("ListBullet", "List Bullet", 21, false, null, 0, 60, bullet: true),
        Style("TableText", "Table Text", 19, false, null, 0, 0),
        Style("TableHead", "Table Head", 19, true, null, 0, 0),
        Style("AfterTable", "After Table", 12, false, null, 0, 60),
        Style("Footer", "footer", 18, false, "5B6875", 0, 0));

    private static Style Style(string id, string name, int size, bool bold, string? color, int before, int after, int? outline = null, bool bullet = false, bool isDefault = false)
    {
        var style = new Style { Type = StyleValues.Paragraph, StyleId = id, Default = isDefault ? true : null };
        style.Append(new StyleName { Val = name });
        if (!isDefault) style.Append(new BasedOn { Val = "Normal" });
        style.Append(new PrimaryStyle());
        var paragraph = new StyleParagraphProperties();
        if (outline is not null) paragraph.Append(new KeepNext());
        if (bullet) paragraph.Append(new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 }));
        paragraph.Append(new SpacingBetweenLines { Before = before.ToString(), After = after.ToString() });
        if (outline is { } level) paragraph.Append(new OutlineLevel { Val = level });
        style.Append(paragraph);
        var run = new StyleRunProperties();
        if (bold) run.Append(new Bold());
        if (color is not null) run.Append(new Color { Val = color });
        run.Append(new FontSize { Val = size.ToString() });
        style.Append(run);
        return style;
    }
}
