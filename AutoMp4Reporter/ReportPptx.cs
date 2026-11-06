using System.IO;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using D = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace AutoMp4Reporter;

public readonly record struct PptSlide(byte[]? Image, string Text);

public static class ReportPptx
{
    const long SlideWidth = 12192000;
    const long SlideHeight = 6858000;
    const long Margin = 457200;

    public static void Create(string path, string? imagePath, string report)
    {
        var paragraphs = report.Replace("\r\n", "\n").Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        if (paragraphs.Count == 0)
        {
            paragraphs.Add("");
        }

        using var document = PresentationDocument.Create(path, PresentationDocumentType.Presentation);
        var presentationPart = document.AddPresentationPart();
        var slideMasterPart = presentationPart.AddNewPart<SlideMasterPart>();
        var slideLayoutPart = slideMasterPart.AddNewPart<SlideLayoutPart>();
        var layoutId = slideMasterPart.GetIdOfPart(slideLayoutPart);
        slideMasterPart.SlideMaster = new P.SlideMaster(
            new P.CommonSlideData(ShapeTree()) { Name = "Blank" },
            ColorMap(),
            new P.SlideLayoutIdList(new P.SlideLayoutId { Id = 2147483649U, RelationshipId = layoutId }));
        slideLayoutPart.SlideLayout = new P.SlideLayout(
            new P.CommonSlideData(ShapeTree()) { Name = "Blank" },
            new P.ColorMapOverride(new D.MasterColorMapping()))
        { Type = P.SlideLayoutValues.Blank };
        slideMasterPart.SlideMaster.Save();
        slideLayoutPart.SlideLayout.Save();

        var slideIdList = new P.SlideIdList();
        uint slideId = 256;
        for (var index = 0; index < paragraphs.Count; index++)
        {
            var slidePart = presentationPart.AddNewPart<SlidePart>();
            slidePart.AddPart(slideLayoutPart);
            slidePart.Slide = BuildSlide(slidePart, paragraphs[index], index == 0 ? imagePath : null);
            slidePart.Slide.Save();
            slideIdList.Append(new P.SlideId
            {
                Id = slideId++,
                RelationshipId = presentationPart.GetIdOfPart(slidePart)
            });
        }

        presentationPart.Presentation = new P.Presentation(
            new P.SlideMasterIdList(new P.SlideMasterId
            {
                Id = 2147483648U,
                RelationshipId = presentationPart.GetIdOfPart(slideMasterPart)
            }),
            slideIdList,
            new P.SlideSize { Cx = (int)SlideWidth, Cy = (int)SlideHeight, Type = P.SlideSizeValues.Screen16x9 },
            new P.NotesSize { Cx = 6858000, Cy = 9144000 });
        presentationPart.Presentation.Save();
    }

    public static IReadOnlyList<PptSlide> Read(string path)
    {
        using var document = PresentationDocument.Open(path, false);
        var presentationPart = document.PresentationPart;
        var slideIds = presentationPart?.Presentation?.SlideIdList;
        if (presentationPart is null || slideIds is null)
        {
            return [];
        }

        var slides = new List<PptSlide>();
        foreach (var slideId in slideIds.Elements<P.SlideId>())
        {
            var relationshipId = slideId.RelationshipId?.Value;
            if (string.IsNullOrEmpty(relationshipId))
            {
                continue;
            }

            var slidePart = (SlidePart)presentationPart.GetPartById(relationshipId);
            byte[]? image = null;
            var imagePart = slidePart.ImageParts.FirstOrDefault();
            if (imagePart is not null)
            {
                using var stream = imagePart.GetStream();
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                image = memory.ToArray();
            }

            var text = string.Join(
                "\n",
                slidePart.Slide?.Descendants<D.Text>().Select(item => item.Text).Where(item => !string.IsNullOrWhiteSpace(item))
                ?? []);
            slides.Add(new PptSlide(image, text.Trim()));
        }

        return slides;
    }

    static P.Slide BuildSlide(SlidePart slidePart, string text, string? imagePath)
    {
        var tree = ShapeTree();
        var textTop = Margin;
        if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
        {
            var (width, height) = FitImage(imagePath, string.IsNullOrWhiteSpace(text));
            var x = (SlideWidth - width) / 2;
            tree.Append(Picture(slidePart, imagePath, x, Margin, width, height));
            textTop = Margin + height + 182880;
        }

        if (!string.IsNullOrWhiteSpace(text) && textTop < SlideHeight - Margin)
        {
            tree.Append(TextShape(text, Margin, textTop, SlideWidth - Margin * 2, SlideHeight - textTop - Margin));
        }

        return new P.Slide(
            new P.CommonSlideData(tree),
            new P.ColorMapOverride(new D.MasterColorMapping()));
    }

    static P.ShapeTree ShapeTree()
    {
        return new P.ShapeTree(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1, Name = "" },
                new P.NonVisualGroupShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties(new D.TransformGroup(
                new D.Offset { X = 0, Y = 0 },
                new D.Extents { Cx = 0, Cy = 0 },
                new D.ChildOffset { X = 0, Y = 0 },
                new D.ChildExtents { Cx = 0, Cy = 0 })));
    }

    static P.ColorMap ColorMap()
    {
        return new P.ColorMap
        {
            Background1 = D.ColorSchemeIndexValues.Light1,
            Text1 = D.ColorSchemeIndexValues.Dark1,
            Background2 = D.ColorSchemeIndexValues.Light2,
            Text2 = D.ColorSchemeIndexValues.Dark2,
            Accent1 = D.ColorSchemeIndexValues.Accent1,
            Accent2 = D.ColorSchemeIndexValues.Accent2,
            Accent3 = D.ColorSchemeIndexValues.Accent3,
            Accent4 = D.ColorSchemeIndexValues.Accent4,
            Accent5 = D.ColorSchemeIndexValues.Accent5,
            Accent6 = D.ColorSchemeIndexValues.Accent6,
            Hyperlink = D.ColorSchemeIndexValues.Hyperlink,
            FollowedHyperlink = D.ColorSchemeIndexValues.FollowedHyperlink
        };
    }

    static P.Picture Picture(SlidePart slidePart, string imagePath, long x, long y, long width, long height)
    {
        var imagePart = slidePart.AddImagePart(ImagePartType.Jpeg);
        using (var stream = File.OpenRead(imagePath))
        {
            imagePart.FeedData(stream);
        }

        return new P.Picture(
            new P.NonVisualPictureProperties(
                new P.NonVisualDrawingProperties { Id = 3, Name = "Picture" },
                new P.NonVisualPictureDrawingProperties(new D.PictureLocks { NoChangeAspect = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.BlipFill(
                new D.Blip { Embed = slidePart.GetIdOfPart(imagePart) },
                new D.Stretch(new D.FillRectangle())),
            new P.ShapeProperties(
                new D.Transform2D(
                    new D.Offset { X = x, Y = y },
                    new D.Extents { Cx = width, Cy = height }),
                new D.PresetGeometry(new D.AdjustValueList()) { Preset = D.ShapeTypeValues.Rectangle }));
    }

    static P.Shape TextShape(string text, long x, long y, long width, long height)
    {
        var properties = new D.RunProperties { Language = "ko-KR", FontSize = 2000, Dirty = false };
        properties.Append(new D.LatinFont { Typeface = "Malgun Gothic" });
        properties.Append(new D.EastAsianFont { Typeface = "Malgun Gothic" });
        properties.Append(new D.ComplexScriptFont { Typeface = "Malgun Gothic" });
        return new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = 2, Name = "Text" },
                new P.NonVisualShapeDrawingProperties(new D.ShapeLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(
                new D.Transform2D(
                    new D.Offset { X = x, Y = y },
                    new D.Extents { Cx = width, Cy = height }),
                new D.PresetGeometry(new D.AdjustValueList()) { Preset = D.ShapeTypeValues.Rectangle },
                new D.NoFill(),
                new D.Outline(new D.NoFill())),
            new P.TextBody(
                new D.BodyProperties { Wrap = D.TextWrappingValues.Square, Anchor = D.TextAnchoringTypeValues.Top },
                new D.ListStyle(),
                new D.Paragraph(
                    new D.Run(
                        properties,
                        new D.Text(Sanitize(text))))));
    }

    static (long Width, long Height) FitImage(string imagePath, bool alone)
    {
        var (pixelsWide, pixelsHigh) = JpegSize(imagePath);
        var width = Math.Max(1, pixelsWide) * 9525L;
        var height = Math.Max(1, pixelsHigh) * 9525L;
        var maxWidth = SlideWidth - Margin * 2;
        var maxHeight = alone ? SlideHeight - Margin * 2 : 3657600L;
        if (width > maxWidth)
        {
            height = height * maxWidth / width;
            width = maxWidth;
        }

        if (height > maxHeight)
        {
            width = width * maxHeight / height;
            height = maxHeight;
        }

        return (width, height);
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
                    return ((size[3] << 8) + size[4], (size[1] << 8) + size[2]);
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
