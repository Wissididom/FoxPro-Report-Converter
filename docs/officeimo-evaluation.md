# Why DOCX, ODT and OTT are written without a library

*Evaluated in December 2026 with OfficeIMO 4.1.0.*

We checked whether [OfficeIMO](https://github.com/EvotecIT/OfficeIMO) could replace `DocxWriter` and `OdtWriter`.
**Decision: keep our own writers.**

## What the output needs

A FoxPro report is a set of text boxes, lines and boxes at exact positions. The document formats therefore need:

- text boxes, lines, rectangles and ellipses, positioned relative to a paragraph
- dashed lines, hatched fills and boxes behind the text
- live fields (page number, page count, date) inside text boxes
- a different header on the first page

OfficeIMO is mainly built for flowing documents made of paragraphs, tables and images.

## Findings

| Area | OfficeIMO 4.1.0 | Consequence |
|---|---|---|
| ODT/OTT | The public ODT API has paragraphs, lists, tables, images, fields and first-page headers, but no text boxes, lines or boxes | The layout cannot be built |
| DOCX to ODT converter | Drops these objects (see below) | Writing only DOCX and converting it is not possible |
| DOCX | Text boxes can be positioned; the shape and line classes have no properties for dashes, hatched fills or placement behind the text | Details would be lost, or need raw XML anyway |

Two converted reports were passed through `OfficeIMO.Word.OpenDocument`. Counts are for the whole ODT file, including headers and footers:

| Report | Our ODT writer | OfficeIMO, from our DOCX |
|---|---|---|
| Receipt | 34 text frames, 8 shapes | 0 text frames, 0 shapes |
| Cash statement | 24 text frames, 6 shapes | 0 text frames, 0 shapes |

The converter does report that content was lost.

## Cost and benefit

- The two writers have about 625 lines. `OdtWriter` (298) would have to stay. `DocxWriter` (327) would shrink, but still has to map every object.
- Both writers have the same structure today. With a library for only one of them, they would drift apart.
- The OfficeIMO packages add roughly 19 MB. Our writers use only what .NET includes.
- In return, we have to handle the quirks of Word and LibreOffice ourselves. The ones found so far are explained in comments in the writers.

## How this was checked

The API was listed from the published NuGet packages by reflection, and the converter was run on two of our DOCX files.
No complete DOCX writer was built with OfficeIMO, so the DOCX row is based on its API, not on a comparison of output.

## When to look at this again

- OfficeIMO gains positioned text boxes and shapes for ODT, or its converter keeps them.
- We want flowing documents instead, for example detail rows as a real Word table. That is what OfficeIMO is good at.
