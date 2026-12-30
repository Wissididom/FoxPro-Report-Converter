# FoxPro Report Converter

Converts Visual FoxPro reports to other formats. It reads the files directly, so neither FoxPro nor its runtime is needed,
and it runs on Linux, Windows and macOS (.NET 10).

| Input | |
|---|---|
| `.frx` + `.frt` | Binary report of Visual FoxPro 9 |
| `.fr2` | Text form written by [FoxBin2Prg](https://github.com/fdbozzo/foxbin2prg) |

| Output | `--to` | |
|---|---|---|
| FastReport .NET (not VCL) | `fastreport` | Working report with bands, groups, totals and translated expressions |
| Word | `docx` | Template; plain fields are merge fields |
| OpenDocument | `odt`, `ott` | Template |
| PDF | `pdf` | Picture of the layout |

**A FoxPro report file contains the layout, not the data.** DOCX, ODT, OTT and PDF therefore show placeholders such as
`«customer.name»`, and each band once. To print real data, use the FastReport output.

## Usage

```sh
dotnet run --project src/FoxReportConverter.Cli -- invoice.frx --to docx,pdf
dotnet run --project src/FoxReportConverter.Cli -- reports/ --recursive --to all --output converted/
```

`--help` lists all options. To get a standalone program:

```sh
dotnet publish src/FoxReportConverter.Cli -c Release -r win-x64 --self-contained   # or linux-x64, osx-arm64
```

FastReport also uses the extension `.frx`, so its files are named `name.fastreport.frx`. Existing files are only overwritten with `--force`.

From code:

```csharp
var diagnostics = new Diagnostics();
var report = ReportConverter.Load("invoice.frx", diagnostics: diagnostics);
File.WriteAllBytes("invoice.docx", ReportConverter.Convert(report, OutputFormat.Docx, diagnostics));
```

## Using the FastReport output

Register a table for every alias before preparing the report. Fields without an alias belong to the main table: the one
named in the data environment, else the alias used most, else `Data`.

```csharp
report.Load("invoice.fastreport.frx");
report.RegisterData(ordersTable, "orders");
report.SetParameterValue("thisform_text1_value", "...");
report.Prepare();
```

- Memory variables and form properties (`m.user`, `thisform.text1.value`) become parameters (`user`, `thisform_text1_value`).
- About 60 FoxPro functions are translated. Others, such as your own, become empty stubs marked `TODO` in the report script.
- Column types are not stored in reports, so they are inferred from use. Check them if a value looks wrong.
- As in FoxPro, data is not sorted; supply it in group order.
- `=` compares like `SET EXACT OFF`, FoxPro's default.

## Limitations

The converter prints a note for whatever it could not carry over in a report.

- Not converted: "remove line if blank", page break after the title, "start group on new column", run expressions of
  bands, and dynamic properties and scripts of Visual FoxPro 9 (`STYLE` metadata).
- Standard deviation and variance totals become sums, because FastReport has no such totals.
- Boxes and lines that span bands keep a fixed height.
- In document formats, print-when conditions are only noted in the object's description, and multi-column reports show one column.
- The printer's unprintable margin is not stored in reports, so it is estimated. Positions can differ by a few millimetres.
- Missing fonts are substituted in PDF output. On Linux, install the Microsoft core fonts or Liberation for best results.
- Reports from FoxPro 2.x are not supported; open and save them in Visual FoxPro 9 first.

## Development

```sh
dotnet test
```

On Linux, the tests need `libgdiplus` for the FastReport engine. The converter itself does not.

`Input` reads both file forms into the model in `Model`; `Expressions` parses FoxPro expressions and translates them to C#;
`Output` has one writer per format. The tests run converted reports in the FastReport Open Source engine and validate DOCX files against the Open XML schema.

DOCX, ODT and OTT are written without a document library; [this evaluation of OfficeIMO](docs/officeimo-evaluation.md) explains why.
