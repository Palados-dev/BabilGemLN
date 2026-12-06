namespace BabilDoc.Documents.Pdf;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.Advanced;
using PdfSharpCore.Pdf.Content;
using PdfSharpCore.Pdf.Content.Objects;
using PdfSharpCore.Pdf.IO;

/// <summary>
/// Removes vector text-showing operators (Tj, TJ, ', ") from PDF page content streams and nested Form XObjects
/// while preserving background watermarks, blueprint grids, vector borders, shading, and embedded images intact.
/// </summary>
public static class PdfTextStripper
{
    /// <summary>
    /// Creates an in-memory copy of a PDF document with all text-showing operators stripped from every page.
    /// Outputs the set of 0-based page indices where text operators were cleanly removed.
    /// Returns null if the PDF cannot be opened or modified (e.g. unsupported encryption).
    /// </summary>
    public static byte[]? CreateTextlessPdfBytes(byte[]? originalPdfBytes, out HashSet<int> strippedPageIndices)
    {
        strippedPageIndices = new HashSet<int>();
        if (originalPdfBytes == null || originalPdfBytes.Length < 16)
        {
            return null;
        }

        try
        {
            using var inStream = new MemoryStream(originalPdfBytes, writable: false);
            using var doc = PdfReader.Open(inStream, PdfDocumentOpenMode.Modify);
            var visitedForms = new HashSet<PdfObject>();

            for (int i = 0; i < doc.PageCount; i++)
            {
                if (StripTextFromPage(doc.Pages[i], visitedForms))
                {
                    strippedPageIndices.Add(i);
                }
            }

            using var outStream = new MemoryStream();
            doc.Save(outStream, closeStream: false);
            return outStream.ToArray();
        }
        catch
        {
            strippedPageIndices.Clear();
            return null;
        }
    }

    public static byte[]? CreateTextlessPdfBytes(byte[]? originalPdfBytes) =>
        CreateTextlessPdfBytes(originalPdfBytes, out _);

    /// <summary>
    /// Strips all text-showing operators from a single PdfPage and any Form XObjects it references.
    /// Returns true if the page content stream was parsed and rewritten cleanly.
    /// </summary>
    public static bool StripTextFromPage(PdfPage page, HashSet<PdfObject>? visitedForms = null)
    {
        if (page == null) return false;
        visitedForms ??= new HashSet<PdfObject>();

        try
        {
            var seq = ContentReader.ReadContent(page);
            var filtered = FilterSequence(seq, out bool removedAny);

            bool removedFromForms = StripTextFromResources(page.Elements.GetDictionary("/Resources"), visitedForms);

            if (removedAny)
            {
                page.Contents.ReplaceContent(filtered);
            }

            return removedAny || removedFromForms || seq.Count == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool StripTextFromResources(PdfDictionary? resources, HashSet<PdfObject> visitedForms)
    {
        if (resources == null) return false;

        var xObjects = resources.Elements.GetDictionary("/XObject");
        if (xObjects == null) return false;

        bool anyRemoved = false;
        foreach (string key in xObjects.Elements.Keys.ToList())
        {
            PdfItem? item = xObjects.Elements[key];
            if (item is PdfReference pdfRef)
            {
                item = pdfRef.Value;
            }

            if (item is not PdfDictionary xObjDict) continue;
            if (!visitedForms.Add(xObjDict)) continue;

            string? subtype = xObjDict.Elements.GetName("/Subtype");
            if (!string.Equals(subtype, "/Form", StringComparison.OrdinalIgnoreCase))
            {
                // Never modify Image XObjects or non-Form entries.
                continue;
            }

            try
            {
                if (xObjDict.Stream != null && xObjDict.Stream.Length > 0)
                {
                    byte[] rawFormBytes = xObjDict.Stream.UnfilteredValue;
                    if (rawFormBytes != null && rawFormBytes.Length > 0)
                    {
                        var formSeq = ContentReader.ReadContent(rawFormBytes);
                        var filteredForm = FilterSequence(formSeq, out bool removed);
                        if (removed)
                        {
                            xObjDict.Stream.Value = WriteSequenceToBytes(filteredForm);
                            xObjDict.Elements.Remove("/Filter");
                            xObjDict.Elements.Remove("/DecodeParms");
                            xObjDict.Elements.SetInteger("/Length", xObjDict.Stream.Value.Length);
                            anyRemoved = true;
                        }
                    }
                }

                // Recurse into nested Form XObject resources.
                if (StripTextFromResources(xObjDict.Elements.GetDictionary("/Resources"), visitedForms))
                {
                    anyRemoved = true;
                }
            }
            catch
            {
                // Skip malformed nested form streams safely.
            }
        }

        return anyRemoved;
    }

    private static CSequence FilterSequence(CSequence source, out bool removedAny)
    {
        var result = new CSequence();
        removedAny = false;
        bool isClippingTextMode = false;

        foreach (CObject obj in source)
        {
            if (obj is COperator op)
            {
                var name = op.OpCode.OpCodeName;
                if (name == OpCodeName.BT)
                {
                    isClippingTextMode = false;
                    result.Add(obj);
                    continue;
                }

                if (name == OpCodeName.ET)
                {
                    isClippingTextMode = false;
                    result.Add(obj);
                    continue;
                }

                if (name == OpCodeName.Tr && op.Operands.Count > 0 && op.Operands[0] is CInteger modeInt)
                {
                    // Text rendering modes 4..7 add glyphs to the clipping path; preserve them to avoid corrupting clips.
                    isClippingTextMode = modeInt.Value >= 4 && modeInt.Value <= 7;
                    result.Add(obj);
                    continue;
                }

                if (!isClippingTextMode &&
                    (name == OpCodeName.Tj ||
                     name == OpCodeName.TJ ||
                     name == OpCodeName.QuoteSingle ||
                     name == OpCodeName.QuoteDbl))
                {
                    removedAny = true;
                    continue;
                }
            }

            result.Add(obj);
        }

        return result;
    }

    private static byte[] WriteSequenceToBytes(CSequence sequence) => sequence.ToContent();
}
