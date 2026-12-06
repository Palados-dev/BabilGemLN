namespace BabilDoc.Vision.Pdf;

using System;
using System.Runtime.InteropServices;
using BabilDoc.Core.Native;

/// <summary>
/// Minimal, ABI-stable P/Invoke bindings for Google PDFium (pdfium.dll) resolved exclusively from AppRoot/runtime/pdfium/win-x64.
/// </summary>
internal static class PdfiumNative
{
    private const string LibName = "pdfium.dll";
    public const int FPDFBitmap_BGRA = 4;
    public const int FPDF_ANNOT = 0x01;
    public const int FPDF_LCD_TEXT = 0x02;
    public const int FPDF_PAGEOBJ_TEXT = 1;
    public const int FPDF_PAGEOBJ_FORM = 5;

    static PdfiumNative()
    {
        NativeLibraryResolver.Register(typeof(PdfiumNative).Assembly);
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_InitLibrary();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_DestroyLibrary();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_LoadMemDocument(IntPtr dataBuf, int size, [MarshalAs(UnmanagedType.LPStr)] string? password);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_CloseDocument(IntPtr document);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetPageCount(IntPtr document);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_ClosePage(IntPtr page);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern double FPDF_GetPageWidth(IntPtr page);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern double FPDF_GetPageHeight(IntPtr page);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr firstScan, int stride);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFBitmap_Destroy(IntPtr bitmap);

    // Native PDF page-object editing APIs (fpdf_edit.h) for universal text removal across all PDF versions (1.0 - 2.0).
    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPage_CountObjects(IntPtr page);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPage_GetObject(IntPtr page, int index);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetType(IntPtr pageObject);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPage_RemoveObject(IntPtr page, IntPtr pageObject);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFPageObj_Destroy(IntPtr pageObject);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPage_GenerateContent(IntPtr page);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFFormObj_CountObjects(IntPtr formObject);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFFormObj_GetObject(IntPtr formObject, uint index);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFFormObj_RemoveObject(IntPtr formObject, IntPtr pageObject);
}
