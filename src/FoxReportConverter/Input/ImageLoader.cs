using FoxReportConverter.Model;
using SkiaSharp;

namespace FoxReportConverter.Input;

/// <summary>Finds pictures referenced by Windows-style paths and normalises them to PNG or JPEG.</summary>
internal sealed class ImageLoader(string reportPath, ConversionOptions options, Diagnostics diagnostics)
{
    private readonly Dictionary<string, ImageData?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ImageData? Load(string fileName)
    {
        if (_cache.TryGetValue(fileName, out var cached)) return cached;
        ImageData? image = null;
        if (Find(fileName) is not { } path) diagnostics.Warn($"Picture not found: {fileName}");
        else if ((image = Decode(File.ReadAllBytes(path))) is null) diagnostics.Warn($"Picture format not supported: {fileName}");
        return _cache[fileName] = image;
    }

    private string? Find(string fileName)
    {
        var parts = fileName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var reportFolder = Path.GetDirectoryName(Path.GetFullPath(reportPath))!;

        if (File.Exists(fileName) && Path.IsPathRooted(fileName)) return fileName;
        if (!Path.IsPathRooted(fileName) && !fileName.Contains(':') && Resolve(reportFolder, parts) is { } relative) return relative;
        // Fall back to the bare file name; the original absolute paths rarely exist on another machine.
        return options.ImageFolders.Prepend(reportFolder)
            .Select(folder => Resolve(folder, parts) ?? Resolve(folder, parts[^1..])).FirstOrDefault(found => found is not null);
    }

    /// <summary>Case-insensitive lookup, because the names come from Windows.</summary>
    private static string? Resolve(string folder, string[] parts)
    {
        string? current = folder;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!Directory.Exists(current)) return null;
            if (parts[i] == ".") continue;
            if (parts[i] == "..") { current = Path.GetDirectoryName(current); continue; }
            var entries = i == parts.Length - 1 ? Directory.EnumerateFiles(current) : Directory.EnumerateDirectories(current);
            current = entries.FirstOrDefault(e => Path.GetFileName(e).Equals(parts[i], StringComparison.OrdinalIgnoreCase));
        }
        return File.Exists(current) ? current : null;
    }

    private static ImageData? Decode(byte[] bytes)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(bytes));
        if (codec is null) return null;
        switch (codec.EncodedFormat)
        {
            case SKEncodedImageFormat.Png: return new ImageData(bytes, "png", codec.Info.Width, codec.Info.Height);
            case SKEncodedImageFormat.Jpeg: return new ImageData(bytes, "jpeg", codec.Info.Width, codec.Info.Height);
        }
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null) return null;
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return new ImageData(png.ToArray(), "png", bitmap.Width, bitmap.Height);
    }
}
