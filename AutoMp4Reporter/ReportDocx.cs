using System.IO;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace AutoMp4Reporter;

enum DocxTemplate
{
    Article,
    Card
}

readonly record struct DocxBlock(byte[]? Image, string Title, string Text);

readonly record struct DocxView(IReadOnlyList<DocxBlock> Blocks, DocxTemplate Template);

static class ReportDocx
{
    const long ArticleImageWidth = 6L * 914400;
    const long CardImageWidth = 2377440;
    const long CardImageHeight = 2194560;

    public static DocxView Read(string path)
    {
        using var document = WordprocessingDocument.Open(path, false);
        var main = document.MainDocumentPart;
        var body = main?.Document?.Body;
        if (main is null || body is null)
        {
            return new DocxView([], DocxTemplate.Article);
        }

        var tables = body.Elements<Table>().ToList();
        if (tables.Count > 0)
        {
            var cards = tables
                .Select(table => ReadCard(main, table))
                .ToList();
            return new DocxView(cards, DocxTemplate.Card);
        }

        return new DocxView(ReadArticle(main, body), DocxTemplate.Article);
    }

    public static void ReplaceImage(string path, string imagePath, int index)
    {
        var view = Read(path);
        Rewrite(
            path,
            view,
            imagePath,
            index,
            view.Blocks.Select(block => new ReportSection(block.Title, block.Text)).ToList());
    }

    public static void ReplaceSections(string path, IReadOnlyList<ReportSection> sections)
    {
        var view = Read(path);
        Rewrite(path, view, replacementImage: null, replacementIndex: -1, sections);
    }

    public static void Create(
        string path,
        IReadOnlyList<string?> imagePaths,
        IReadOnlyList<ReportSection> sections,
        DocxTemplate template = DocxTemplate.Article)
    {
        using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        main.Document = new Document(new Body());
        var body = main.Document.Body!;
        if (template == DocxTemplate.Card)
        {
            FillCard(body, main, imagePaths, sections);
        }
        else
        {
            FillArticle(body, main, imagePaths, sections);
        }

        main.Document.Save();
    }

    static void Rewrite(
        string path,
        DocxView view,
        string? replacementImage,
        int replacementIndex,
        IReadOnlyList<ReportSection> sections)
    {
        var temps = new List<string?>();
        var created = new List<string>();
        try
        {
            foreach (var block in view.Blocks)
            {
                if (block.Image is { Length: > 0 })
                {
                    var temp = Path.Combine(Path.GetTempPath(), "amr-" + Guid.NewGuid().ToString("N") + ".jpg");
                    File.WriteAllBytes(temp, block.Image);
                    temps.Add(temp);
                    created.Add(temp);
                }
                else
                {
                    temps.Add(null);
                }
            }

            if (replacementImage is not null)
            {
                while (temps.Count <= replacementIndex)
                {
                    temps.Add(null);
                }

                temps[replacementIndex] = replacementImage;
            }

            Create(path, temps, sections, view.Template);
        }
        finally
        {
            foreach (var temp in created)
            {
                if (temp == replacementImage)
                {
                    continue;
                }

                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    static List<DocxBlock> ReadArticle(MainDocumentPart main, Body body)
    {
        var paragraphs = body.Elements<Paragraph>().ToList();
        var hasTitles = paragraphs.Any(paragraph =>
            ImageBytes(main, paragraph) is null && LooksLikeTitle(paragraph.InnerText));
        if (!hasTitles)
        {
            return ReadLegacyArticle(main, body);
        }

        var blocks = new List<DocxBlock>();
        string? title = null;
        byte[]? image = null;
        foreach (var paragraph in paragraphs)
        {
            var picture = ImageBytes(main, paragraph);
            if (picture is not null)
            {
                image = picture;
                continue;
            }

            var raw = paragraph.InnerText.Trim();
            if (raw.Length == 0)
            {
                continue;
            }

            if (LooksLikeTitle(raw) || title is null)
            {
                if (title is not null)
                {
                    blocks.Add(new DocxBlock(image, title, ""));
                    image = null;
                }

                title = StripBullet(raw);
                continue;
            }

            blocks.Add(new DocxBlock(image, title, StripBullet(raw)));
            title = null;
            image = null;
        }

        if (title is not null)
        {
            blocks.Add(new DocxBlock(image, title, ""));
        }

        return blocks;
    }

    static bool LooksLikeTitle(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith('•') || trimmed.StartsWith('·');
    }

    static List<DocxBlock> ReadLegacyArticle(MainDocumentPart main, Body body)
    {
        var images = new List<byte[]?>();
        var texts = new List<string>();
        foreach (var paragraph in body.Elements<Paragraph>())
        {
            var image = ImageBytes(main, paragraph);
            if (image is not null)
            {
                images.Add(image);
                continue;
            }

            var text = paragraph.InnerText.Trim();
            if (text.Length > 0)
            {
                texts.Add(text);
            }
        }

        var count = Math.Max(images.Count, texts.Count);
        var blocks = new List<DocxBlock>();
        for (var index = 0; index < count; index++)
        {
            blocks.Add(new DocxBlock(
                index < images.Count ? images[index] : null,
                "",
                index < texts.Count ? texts[index] : ""));
        }

        return blocks;
    }

    static DocxBlock ReadCard(MainDocumentPart main, Table table)
    {
        var image = ImageBytes(main, table);
        var cell = table.Elements<TableRow>().FirstOrDefault()?.Elements<TableCell>().Skip(1).FirstOrDefault();
        if (cell is null)
        {
            return new DocxBlock(image, "", "");
        }

        var texts = cell.Elements<Paragraph>()
            .Select(paragraph => StripBullet(paragraph.InnerText.Trim()))
            .Where(text => text.Length > 0)
            .ToList();
        if (texts.Count == 0)
        {
            return new DocxBlock(image, "", "");
        }

        if (texts.Count == 1)
        {
            return new DocxBlock(image, "", texts[0]);
        }

        return new DocxBlock(image, texts[0], string.Join(" ", texts.Skip(1)));
    }

    static void FillArticle(
        Body body,
        MainDocumentPart main,
        IReadOnlyList<string?> imagePaths,
        IReadOnlyList<ReportSection> sections)
    {
        var count = Math.Max(Math.Max(imagePaths.Count, sections.Count), 1);
        uint imageId = 1;
        for (var index = 0; index < count; index++)
        {
            var section = index < sections.Count ? sections[index] : new ReportSection("", "");
            if (section.Title.Length > 0)
            {
                body.Append(TitleParagraph(section.Title));
            }

            var imagePath = index < imagePaths.Count ? imagePaths[index] : null;
            if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
            {
                body.Append(ImageParagraph(main, imagePath, imageId++, ArticleImageWidth));
                body.Append(new Paragraph());
            }

            if (section.Body.Length > 0)
            {
                body.Append(TextParagraph(section.Body));
            }

            if (index < count - 1)
            {
                body.Append(new Paragraph());
            }
        }
    }

    static void FillCard(
        Body body,
        MainDocumentPart main,
        IReadOnlyList<string?> imagePaths,
        IReadOnlyList<ReportSection> sections)
    {
        var count = Math.Max(Math.Max(imagePaths.Count, sections.Count), 1);
        uint imageId = 1;
        for (var index = 0; index < count; index++)
        {
            var imagePath = index < imagePaths.Count ? imagePaths[index] : null;
            string? relationshipId = null;
            if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
            {
                relationshipId = AddImage(main, imagePath);
            }

            var section = index < sections.Count ? sections[index] : new ReportSection("", "");
            body.Append(CardTable(main, imagePath, relationshipId, section, imageId++));
            body.Append(new Paragraph());
        }
    }

    static Table CardTable(
        MainDocumentPart main,
        string? imagePath,
        string? relationshipId,
        ReportSection section,
        uint imageId)
    {
        var imageCell = new TableCell(
            new TableCellProperties(
                new TableCellWidth { Width = "2000", Type = TableWidthUnitValues.Pct },
                new TableCellVerticalAlignment { Val = TableVerticalAlignmentValues.Center }));
        if (relationshipId is not null && !string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
        {
            imageCell.Append(ImageParagraph(main, imagePath, imageId, CardImageWidth, CardImageHeight, relationshipId));
        }
        else
        {
            imageCell.Append(new Paragraph());
        }

        var textCell = new TableCell(
            new TableCellProperties(
                new TableCellWidth { Width = "3000", Type = TableWidthUnitValues.Pct },
                new TableCellVerticalAlignment { Val = TableVerticalAlignmentValues.Center }));
        if (section.Title.Length > 0)
        {
            textCell.Append(TitleParagraph(section.Title));
        }

        if (section.Body.Length > 0)
        {
            textCell.Append(TextParagraph(section.Body));
        }
        else if (section.Title.Length == 0)
        {
            textCell.Append(new Paragraph());
        }

        var row = new TableRow();
        row.Append(imageCell);
        row.Append(textCell);

        var table = new Table(
            new TableProperties(
                new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },
                new TableLayout { Type = TableLayoutValues.Fixed },
                CardBorders(),
                new TableCellMarginDefault(
                    new TopMargin { Width = "160", Type = TableWidthUnitValues.Dxa },
                    new BottomMargin { Width = "160", Type = TableWidthUnitValues.Dxa },
                    new TableCellLeftMargin { Width = 160, Type = TableWidthValues.Dxa },
                    new TableCellRightMargin { Width = 160, Type = TableWidthValues.Dxa })),
            new TableGrid(
                new GridColumn { Width = "3600" },
                new GridColumn { Width = "5400" }));
        table.Append(row);
        return table;
    }

    static TableBorders CardBorders()
    {
        const string color = "E5E7EB";
        return new TableBorders(
            new TopBorder { Val = BorderValues.Single, Color = color, Size = 8, Space = 0 },
            new LeftBorder { Val = BorderValues.Single, Color = color, Size = 8, Space = 0 },
            new BottomBorder { Val = BorderValues.Single, Color = color, Size = 8, Space = 0 },
            new RightBorder { Val = BorderValues.Single, Color = color, Size = 8, Space = 0 },
            new InsideHorizontalBorder { Val = BorderValues.Nil },
            new InsideVerticalBorder { Val = BorderValues.Nil });
    }

    static byte[]? ImageBytes(MainDocumentPart main, OpenXmlElement scope)
    {
        var embed = scope.Descendants<A.Blip>().FirstOrDefault()?.Embed?.Value;
        if (string.IsNullOrEmpty(embed))
        {
            return null;
        }

        if (main.GetPartById(embed) is not ImagePart imagePart)
        {
            return null;
        }

        using var stream = imagePart.GetStream();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    static Paragraph TitleParagraph(string text)
    {
        var run = new Run(
            new RunProperties(
                new Bold(),
                new RunFonts { Ascii = "Malgun Gothic", HighAnsi = "Malgun Gothic", EastAsia = "Malgun Gothic" },
                new FontSize { Val = "22" },
                new FontSizeComplexScript { Val = "22" }),
            new Text("• " + Sanitize(text)) { Space = SpaceProcessingModeValues.Preserve });
        return new Paragraph(
            new ParagraphProperties(
                new SpacingBetweenLines { After = "120", Line = "276", LineRule = LineSpacingRuleValues.Auto }),
            run);
    }

    static Paragraph TextParagraph(string text)
    {
        var run = new Run(
            new RunProperties(
                new RunFonts { Ascii = "Malgun Gothic", HighAnsi = "Malgun Gothic", EastAsia = "Malgun Gothic" },
                new FontSize { Val = "22" },
                new FontSizeComplexScript { Val = "22" }),
            new Text(Sanitize(text)) { Space = SpaceProcessingModeValues.Preserve });
        return new Paragraph(
            new ParagraphProperties(
                new SpacingBetweenLines { After = "200", Line = "276", LineRule = LineSpacingRuleValues.Auto }),
            run);
    }

    static string AddImage(MainDocumentPart main, string imagePath)
    {
        var imagePart = main.AddImagePart(ImagePartType.Jpeg);
        using var stream = File.OpenRead(imagePath);
        imagePart.FeedData(stream);
        return main.GetIdOfPart(imagePart);
    }

    static Paragraph ImageParagraph(
        MainDocumentPart main,
        string imagePath,
        uint imageId,
        long maxWidth,
        long maxHeight = 0,
        string? relationshipId = null)
    {
        relationshipId ??= AddImage(main, imagePath);
        var (pixelWidth, pixelHeight) = JpegSize(imagePath);
        const long emusPerPixel = 9525;
        var width = Math.Max(1, pixelWidth) * emusPerPixel;
        var height = Math.Max(1, pixelHeight) * emusPerPixel;
        if (width > maxWidth)
        {
            height = height * maxWidth / width;
            width = maxWidth;
        }

        if (maxHeight > 0 && height > maxHeight)
        {
            width = width * maxHeight / height;
            height = maxHeight;
        }

        var drawing = new Drawing(
            new DW.Inline(
                new DW.Extent { Cx = width, Cy = height },
                new DW.EffectExtent { LeftEdge = 0, TopEdge = 0, RightEdge = 0, BottomEdge = 0 },
                new DW.DocProperties { Id = imageId, Name = "Keyframe " + imageId },
                new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(
                    new A.GraphicData(
                        new PIC.Picture(
                            new PIC.NonVisualPictureProperties(
                                new PIC.NonVisualDrawingProperties { Id = imageId, Name = Path.GetFileName(imagePath) },
                                new PIC.NonVisualPictureDrawingProperties()),
                            new PIC.BlipFill(
                                new A.Blip { Embed = relationshipId, CompressionState = A.BlipCompressionValues.Print },
                                new A.Stretch(new A.FillRectangle())),
                            new PIC.ShapeProperties(
                                new A.Transform2D(
                                    new A.Offset { X = 0, Y = 0 },
                                    new A.Extents { Cx = width, Cy = height }),
                                new A.PresetGeometry(new A.AdjustValueList())
                                { Preset = A.ShapeTypeValues.Rectangle })))
                    { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
            {
                DistanceFromTop = 0,
                DistanceFromBottom = 0,
                DistanceFromLeft = 0,
                DistanceFromRight = 0
            });

        return new Paragraph(new Run(drawing));
    }

    static (int Width, int Height) JpegSize(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[2];
        if (stream.Read(header) != 2 || header[0] != 0xFF || header[1] != 0xD8)
        {
            return (1280, 720);
        }

        Span<byte> marker = stackalloc byte[4];
        while (stream.Read(marker) == 4)
        {
            if (marker[0] != 0xFF)
            {
                break;
            }

            var length = (marker[2] << 8) + marker[3];
            if (marker[1] is >= 0xC0 and <= 0xC3)
            {
                Span<byte> size = stackalloc byte[5];
                if (stream.Read(size) == 5)
                {
                    var height = (size[1] << 8) + size[2];
                    var width = (size[3] << 8) + size[4];
                    return (width, height);
                }

                break;
            }

            if (length < 2 || stream.Seek(length - 2, SeekOrigin.Current) < 0)
            {
                break;
            }
        }

        return (1280, 720);
    }

    static string StripBullet(string text)
    {
        return text.TrimStart('•', '·', '-', '–', ' ').Trim();
    }

    static string Sanitize(string text)
    {
        return new string(text.Where(ch => ch == '\t' || ch == '\n' || ch == '\r' || (ch >= ' ' && ch != '\uFFFE' && ch != '\uFFFF')).ToArray());
    }
}
