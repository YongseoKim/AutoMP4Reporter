using System.IO;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace AutoMp4Reporter;

readonly record struct DocxView(byte[]? Image, IReadOnlyList<string> Paragraphs);

static class ReportDocx
{
    public static DocxView Read(string path)
    {
        using var document = WordprocessingDocument.Open(path, false);
        var main = document.MainDocumentPart;
        var body = main?.Document?.Body;
        if (main is null || body is null)
        {
            return new DocxView(null, []);
        }

        byte[]? image = null;
        var imagePart = main.ImageParts.FirstOrDefault();
        if (imagePart is not null)
        {
            using var stream = imagePart.GetStream();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            image = memory.ToArray();
        }

        var paragraphs = body
            .Elements<Paragraph>()
            .Select(paragraph => paragraph.InnerText.Trim())
            .Where(text => text.Length > 0)
            .ToList();
        return new DocxView(image, paragraphs);
    }

    public static void ReplaceImage(string path, string imagePath)
    {
        var view = Read(path);
        Create(path, imagePath, string.Join("\n\n", view.Paragraphs));
    }

    public static void ReplaceParagraphs(string path, IReadOnlyList<string> paragraphs)
    {
        using var document = WordprocessingDocument.Open(path, true);
        var body = document.MainDocumentPart?.Document?.Body;
        if (body is null)
        {
            return;
        }

        foreach (var paragraph in body.Elements<Paragraph>().ToList())
        {
            if (paragraph.Descendants<Drawing>().Any() || string.IsNullOrWhiteSpace(paragraph.InnerText))
            {
                continue;
            }

            paragraph.Remove();
        }

        foreach (var text in paragraphs)
        {
            var line = text.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            body.Append(new Paragraph(new Run(new Text(Sanitize(line)) { Space = SpaceProcessingModeValues.Preserve })));
        }

        document.MainDocumentPart!.Document!.Save();
    }

    public static void Create(string path, string? imagePath, string report)
    {
        using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        main.Document = new Document(new Body());
        var body = main.Document.Body!;
        if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
        {
            body.Append(ImageParagraph(main, imagePath, 1));
            body.Append(new Paragraph());
        }

        foreach (var line in report.Replace("\r\n", "\n").Split('\n'))
        {
            var text = line.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            body.Append(new Paragraph(new Run(new Text(Sanitize(text)) { Space = SpaceProcessingModeValues.Preserve })));
        }

        main.Document.Save();
    }

    static Paragraph ImageParagraph(MainDocumentPart main, string imagePath, uint imageId)
    {
        var imagePart = main.AddImagePart(ImagePartType.Jpeg);
        using (var stream = File.OpenRead(imagePath))
        {
            imagePart.FeedData(stream);
        }

        var (pixelWidth, pixelHeight) = JpegSize(imagePath);
        const long emusPerPixel = 9525;
        var width = pixelWidth * emusPerPixel;
        var height = pixelHeight * emusPerPixel;
        const long maxWidth = 6L * 914400;
        if (width > maxWidth)
        {
            height = height * maxWidth / width;
            width = maxWidth;
        }

        var relationshipId = main.GetIdOfPart(imagePart);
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

    static string Sanitize(string text)
    {
        return new string(text.Where(ch => ch == '\t' || ch == '\n' || ch == '\r' || (ch >= ' ' && ch != '\uFFFE' && ch != '\uFFFF')).ToArray());
    }
}
