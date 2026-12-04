using MigraDocCore.DocumentObjectModel.MigraDoc.DocumentObjectModel.Shapes;
using PdfSharpCore.Fonts;
using PdfSharpCore.Utils;
using SixLabors.ImageSharp.PixelFormats;

namespace SendDoc.Api.Services;

/// <summary>
/// PdfSharpCore nao usa as fontes do GDI. Carrega TTF do Windows (Arial) para o laudo de boleto.
/// </summary>
public sealed class WindowsTtfFontResolver : IFontResolver
{
    public string DefaultFontName => "Arial";

    public const string FaceRegular = "Arial#";
    public const string FaceBold = "Arial#b";
    public const string FaceItalic = "Arial#i";
    public const string FaceBoldItalic = "Arial#bi";

    private static readonly object Gate = new();
    private static bool _applied;

    public static void Ensure()
    {
        if (_applied)
            return;

        lock (Gate)
        {
            if (_applied)
                return;

            try
            {
                GlobalFontSettings.FontResolver ??= new WindowsTtfFontResolver();
            }
            catch (InvalidOperationException)
            {
                // Ja havia um resolver; segue com o que estiver configurado.
            }

            try
            {
                ImageSource.ImageSourceImpl ??= new ImageSharpImageSource<Rgba32>();
            }
            catch
            {
                // Sem ImageSource o PDF ainda sai; so a logo PNG pode falhar.
            }

            _applied = true;
        }
    }

    public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic)
    {
        if (isBold && isItalic)
            return new FontResolverInfo(FaceBoldItalic);
        if (isBold)
            return new FontResolverInfo(FaceBold);
        if (isItalic)
            return new FontResolverInfo(FaceItalic);
        return new FontResolverInfo(FaceRegular);
    }

    public byte[] GetFont(string faceName)
    {
        var file = faceName switch
        {
            FaceBold => "arialbd.ttf",
            FaceItalic => "ariali.ttf",
            FaceBoldItalic => "arialbi.ttf",
            _ => "arial.ttf"
        };

        foreach (var dir in FontDirectories())
        {
            var path = Path.Combine(dir, file);
            if (File.Exists(path))
                return File.ReadAllBytes(path);

            var match = Directory.EnumerateFiles(dir, file, SearchOption.TopDirectoryOnly)
                .FirstOrDefault(p => string.Equals(Path.GetFileName(p), file, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                return File.ReadAllBytes(match);
        }

        foreach (var fallback in new[] { "arial.ttf", "calibri.ttf", "segoeui.ttf", "tahoma.ttf" })
        {
            foreach (var dir in FontDirectories())
            {
                var path = Path.Combine(dir, fallback);
                if (File.Exists(path))
                    return File.ReadAllBytes(path);
            }
        }

        throw new FileNotFoundException("Nenhuma fonte TTF encontrada em Windows\\Fonts para o laudo PDF.");
    }

    private static IEnumerable<string> FontDirectories()
    {
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (!string.IsNullOrWhiteSpace(fonts) && Directory.Exists(fonts))
            yield return fonts;

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        yield return @"C:\Windows\Fonts";
    }
}
