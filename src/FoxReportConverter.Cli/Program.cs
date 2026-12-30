using FoxReportConverter;
using System.Text;

const string Usage = """
    Converts Visual FoxPro reports (.frx/.frt and FoxBin2Prg .fr2) without the FoxPro runtime.

    Usage: frxconvert <file or folder>... --to <formats> [options]

      -t, --to <list>          fastreport, docx, odt, ott, pdf (comma separated) or all
      -o, --output <folder>    Target folder (default: next to each report)
      -r, --recursive          Include subfolders of given folders
      -f, --force              Overwrite existing output files
          --images <folder>    Also look for pictures here (repeatable)
          --codepage <number>  Override the code page stored in the report, e.g. 1252
          --paper <name>       Paper if the report records none: A3, A4 (default), A5, Letter, Legal
      -q, --quiet              Do not list conversion warnings
      -h, --help               Show this help

    Exit code: 0 = all converted, 1 = some failed, 2 = wrong arguments.
    """;

Console.OutputEncoding = Encoding.UTF8;
var inputs = new List<string>();
var formats = new List<OutputFormat>();
var images = new List<string>();
string? outputFolder = null;
var paper = "A4";
int? codePage = null;
bool recursive = false, force = false, quiet = false;

try
{
    for (var i = 0; i < args.Length; i++)
    {
        string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value.");
        switch (args[i])
        {
            case "-h" or "--help": Console.WriteLine(Usage); return 0;
            case "-t" or "--to":
                foreach (var name in Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (name.Equals("all", StringComparison.OrdinalIgnoreCase)) formats.AddRange(Enum.GetValues<OutputFormat>());
                    else if (char.IsLetter(name[0]) && Enum.TryParse<OutputFormat>(name, ignoreCase: true, out var format)) formats.Add(format);
                    else throw new ArgumentException($"Unknown format '{name}'.");
                break;
            case "-o" or "--output": outputFolder = Value(); break;
            case "-r" or "--recursive": recursive = true; break;
            case "-f" or "--force": force = true; break;
            case "-q" or "--quiet": quiet = true; break;
            case "--images": images.Add(Value()); break;
            case "--paper":
                paper = Value();
                if (paper.ToUpperInvariant() is not ("A3" or "A4" or "A5" or "LETTER" or "LEGAL")) throw new ArgumentException($"Unknown paper '{paper}'.");
                break;
            case "--codepage":
                codePage = int.TryParse(Value(), out var number) ? number : throw new ArgumentException("--codepage needs a number.");
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                try { Encoding.GetEncoding(number); } catch (Exception e) when (e is ArgumentException or NotSupportedException) { throw new ArgumentException($"Unknown code page {number}."); }
                break;
            case ['-', ..]: throw new ArgumentException($"Unknown option '{args[i]}'.");
            default: inputs.Add(args[i]); break;
        }
    }
    if (inputs.Count == 0) throw new ArgumentException("No input given.");
    if (formats.Count == 0) throw new ArgumentException("No output format given; use --to.");
}
catch (ArgumentException e)
{
    Console.Error.WriteLine($"{e.Message}\n\n{Usage}");
    return 2;
}

var options = new ConversionOptions { CodePage = codePage, ImageFolders = images, DefaultPaper = paper };
var search = new EnumerationOptions { RecurseSubdirectories = recursive };
int converted = 0, failed = 0;
var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
foreach (var input in inputs)
{
    // With folders, keep the subfolder structure in the output folder.
    var isFolder = Directory.Exists(input);
    var files = !isFolder ? [input]
        : Directory.EnumerateFiles(input, "*", search)
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".frx" or ".fr2" && !f.EndsWith(".fastreport.frx", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
    if (files.Length == 0) Console.Error.WriteLine($"No reports found in {input}");
    foreach (var file in files)
    {
        var folder = outputFolder is null ? Path.GetDirectoryName(Path.GetFullPath(file))!
            : isFolder ? Path.Combine(outputFolder, Path.GetDirectoryName(Path.GetRelativePath(input, file)) ?? "") : outputFolder;
        Convert(file, folder);
    }
}
Console.WriteLine($"{converted} converted, {failed} failed");
return failed == 0 ? 0 : 1;

void Convert(string file, string folder)
{
    var diagnostics = new Diagnostics();
    try
    {
        if (!File.Exists(file)) throw new FileNotFoundException("File not found.");
        var report = ReportConverter.Load(file, options, diagnostics);
        // Write only after every format has succeeded.
        var results = formats.Distinct().Select(format =>
        {
            var extension = ReportConverter.CreateWriter(format).FileExtension;
            var target = Path.Combine(folder, Path.GetFileNameWithoutExtension(file) + extension);
            // report.frx and report.fr2 side by side would claim the same name.
            if (written.Contains(Path.GetFullPath(target))) target = Path.Combine(folder, Path.GetFileName(file) + extension);
            if (File.Exists(target) && !force) throw new IOException($"{target} already exists; use --force to overwrite.");
            return (Target: target, Bytes: ReportConverter.Convert(report, format, diagnostics));
        }).ToList();
        Directory.CreateDirectory(folder);
        Console.WriteLine(file);
        foreach (var (target, bytes) in results)
        {
            File.WriteAllBytes(target, bytes);
            written.Add(Path.GetFullPath(target));
            Console.WriteLine($"  -> {target}");
        }
        converted++;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"{file}\n  error: {e.Message}");
        failed++;
    }
    if (!quiet) foreach (var warning in diagnostics.Warnings) Console.Error.WriteLine($"  note: {warning}");
}
