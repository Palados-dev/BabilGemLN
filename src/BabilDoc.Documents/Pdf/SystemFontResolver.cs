namespace BabilDoc.Documents.Pdf;

using System;
using System.Collections.Concurrent;
using System.IO;
using BabilDoc.Core.Services;
using PdfSharpCore.Fonts;

/// <summary>
/// Resolves Windows and portable AppRoot TrueType Unicode fonts for PdfSharpCore so Turkish, Cyrillic, and European diacritics render accurately.
/// </summary>
public sealed class SystemFontResolver : IFontResolver
{
    private static readonly object RegistrationLock = new();
    private static bool _registered;
    private readonly ConcurrentDictionary<string, byte[]> _fontCache = new(StringComparer.OrdinalIgnoreCase);

    public string DefaultFontName => "Segoe UI";

    public static void EnsureRegistered()
    {
        if (_registered)
        {
            return;
        }

        lock (RegistrationLock)
        {
            if (!_registered)
            {
                GlobalFontSettings.FontResolver = new SystemFontResolver();
                _registered = true;
            }
        }
    }

    public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic)
    {
        string lower = (familyName ?? "segoe ui").ToLowerInvariant();
        string baseKey = lower switch
        {
            var s when s.Contains("georgia") => "georgia",
            var s when s.Contains("calibri") => "calibri",
            var s when s.Contains("cambria") => "cambria",
            var s when s.Contains("verdana") => "verdana",
            var s when s.Contains("tahoma") => "tahoma",
            var s when s.Contains("times") || s.Contains("serif") => "times",
            var s when s.Contains("consolas") || s.Contains("courier") || s.Contains("mono") => "consolas",
            var s when s.Contains("arial") || s.Contains("helvetica") => "arial",
            _ => "segoeui"
        };

        string styleSuffix = (isBold, isItalic) switch
        {
            (true, true) => "_bi",
            (true, false) => "_b",
            (false, true) => "_i",
            _ => "_r"
        };

        return new FontResolverInfo(baseKey + styleSuffix);
    }

    public byte[] GetFont(string faceName)
    {
        return _fontCache.GetOrAdd(faceName, LoadFontBytes);
    }

    private static byte[] LoadFontBytes(string faceName)
    {
        string[] candidateFiles = faceName.ToLowerInvariant() switch
        {
            "segoeui_b" => ["segoeuib.ttf", "arialbd.ttf", "segoeui.ttf"],
            "segoeui_i" => ["segoeuii.ttf", "ariali.ttf", "segoeui.ttf"],
            "segoeui_bi" => ["segoeuiz.ttf", "arialbi.ttf", "segoeuib.ttf", "segoeui.ttf"],
            "arial_b" => ["arialbd.ttf", "segoeuib.ttf", "arial.ttf"],
            "arial_i" => ["ariali.ttf", "segoeuii.ttf", "arial.ttf"],
            "arial_bi" => ["arialbi.ttf", "arialbd.ttf", "arial.ttf"],
            "georgia_r" => ["georgia.ttf", "times.ttf", "segoeui.ttf"],
            "georgia_b" => ["georgiab.ttf", "georgia.ttf", "timesbd.ttf"],
            "georgia_i" => ["georgiai.ttf", "georgia.ttf", "timesi.ttf"],
            "georgia_bi" => ["georgiaz.ttf", "georgiab.ttf", "georgia.ttf"],
            "calibri_r" => ["calibri.ttf", "segoeui.ttf", "arial.ttf"],
            "calibri_b" => ["calibrib.ttf", "calibri.ttf", "segoeuib.ttf"],
            "calibri_i" => ["calibrii.ttf", "calibri.ttf", "segoeuii.ttf"],
            "calibri_bi" => ["calibriz.ttf", "calibrib.ttf", "calibri.ttf"],
            "cambria_r" => ["cambria.ttc", "georgia.ttf", "times.ttf"],
            "cambria_b" => ["cambriab.ttf", "georgiab.ttf", "timesbd.ttf"],
            "verdana_r" => ["verdana.ttf", "segoeui.ttf", "arial.ttf"],
            "verdana_b" => ["verdanab.ttf", "verdana.ttf"],
            "verdana_i" => ["verdanai.ttf", "verdana.ttf"],
            "tahoma_r" => ["tahoma.ttf", "segoeui.ttf", "arial.ttf"],
            "tahoma_b" => ["tahomabd.ttf", "tahoma.ttf"],
            "times_r" => ["times.ttf", "georgia.ttf", "arial.ttf", "segoeui.ttf"],
            "times_b" => ["timesbd.ttf", "times.ttf", "arialbd.ttf"],
            "times_i" => ["timesi.ttf", "times.ttf", "ariali.ttf"],
            "times_bi" => ["timesbi.ttf", "timesbd.ttf", "times.ttf"],
            "consolas_r" => ["consola.ttf", "cour.ttf", "segoeui.ttf"],
            "consolas_b" => ["consolab.ttf", "consola.ttf", "arialbd.ttf"],
            "consolas_i" => ["consolai.ttf", "consola.ttf"],
            "consolas_bi" => ["consolaz.ttf", "consolab.ttf", "consola.ttf"],
            _ => ["segoeui.ttf", "arial.ttf", "calibri.ttf", "tahoma.ttf"]
        };

        string windowsFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string portableFonts = Path.Combine(PortableSandboxManager.AppRoot, "assets", "fonts");

        foreach (string file in candidateFiles)
        {
            string localPath = Path.Combine(portableFonts, file);
            if (File.Exists(localPath))
            {
                return File.ReadAllBytes(localPath);
            }

            if (!string.IsNullOrEmpty(windowsFonts))
            {
                string winPath = Path.Combine(windowsFonts, file);
                if (File.Exists(winPath))
                {
                    return File.ReadAllBytes(winPath);
                }
            }
        }

        // Last-resort scan for any TrueType font on disk.
        if (!string.IsNullOrEmpty(windowsFonts) && Directory.Exists(windowsFonts))
        {
            foreach (string ttf in Directory.EnumerateFiles(windowsFonts, "*.ttf"))
            {
                return File.ReadAllBytes(ttf);
            }
        }

        throw new FileNotFoundException($"Could not resolve TrueType Unicode font for '{faceName}'.");
    }
}
