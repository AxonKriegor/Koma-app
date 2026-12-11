using System.Runtime.InteropServices;

namespace Koma.Formats.Pdf;

/// <summary>
/// Lo justo de PDFium (pdfium.dll, el motor de PDF de Chrome, del paquete bblanchon.PDFium). PDFium no admite dos llamadas
/// a la vez en un mismo proceso: todo pasa por <see cref="Sync"/>. Para dibujar con varios núcleos se usan procesos
/// aparte (<see cref="PdfHelperLauncher"/>), cada uno con su propio PDFium.
/// </summary>
internal static class Pdfium
{
    private const string Dll = "pdfium";

    public static readonly Lock Sync = new();
    private static bool _ready;

    public const int ObjText = 1;
    public const int ObjImage = 3;
    public const int TextInvisible = 3;
    public const int BitmapBgra = 4;
    public const int RenderAnnotations = 0x01;

    /// <summary>Hay que llamarla con <see cref="Sync"/> tomado.</summary>
    public static void Init()
    {
        if (_ready) return;
        FPDF_InitLibrary();
        _ready = true;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Matrix
    {
        public float A, B, C, D, E, F;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public float Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ImageMetadata
    {
        public uint Width, Height;
        public float HorizontalDpi, VerticalDpi;
        public uint BitsPerPixel;
        public int ColorSpace;
        public int MarkedContentId;
    }

    // «unsigned long» de C es de 32 bits en Windows.
    [DllImport(Dll)] public static extern void FPDF_InitLibrary();
    [DllImport(Dll)] public static extern IntPtr FPDF_LoadMemDocument64(IntPtr data, nuint size, [MarshalAs(UnmanagedType.LPStr)] string? password);
    [DllImport(Dll)] public static extern uint FPDF_GetLastError();
    [DllImport(Dll)] public static extern void FPDF_CloseDocument(IntPtr doc);
    [DllImport(Dll)] public static extern int FPDF_GetPageCount(IntPtr doc);
    [DllImport(Dll)] public static extern IntPtr FPDF_LoadPage(IntPtr doc, int index);
    [DllImport(Dll)] public static extern void FPDF_ClosePage(IntPtr page);
    [DllImport(Dll)] public static extern float FPDF_GetPageWidthF(IntPtr page);
    [DllImport(Dll)] public static extern float FPDF_GetPageHeightF(IntPtr page);
    [DllImport(Dll)] public static extern int FPDF_GetPageBoundingBox(IntPtr page, out Rect rect);
    [DllImport(Dll)] public static extern int FPDFPage_GetRotation(IntPtr page);
    [DllImport(Dll)] public static extern int FPDFPage_GetAnnotCount(IntPtr page);
    [DllImport(Dll)] public static extern int FPDFPage_CountObjects(IntPtr page);
    [DllImport(Dll)] public static extern IntPtr FPDFPage_GetObject(IntPtr page, int index);
    [DllImport(Dll)] public static extern int FPDFPageObj_GetType(IntPtr obj);
    [DllImport(Dll)] public static extern int FPDFPageObj_GetBounds(IntPtr obj, out float left, out float bottom, out float right, out float top);
    [DllImport(Dll)] public static extern int FPDFPageObj_GetMatrix(IntPtr obj, out Matrix matrix);
    [DllImport(Dll)] public static extern int FPDFTextObj_GetTextRenderMode(IntPtr text);
    [DllImport(Dll)] public static extern int FPDFImageObj_GetImageFilterCount(IntPtr image);
    [DllImport(Dll)] public static extern uint FPDFImageObj_GetImageFilter(IntPtr image, int index, byte[]? buffer, uint length);
    [DllImport(Dll)] public static extern int FPDFImageObj_GetImageMetadata(IntPtr image, IntPtr page, out ImageMetadata metadata);
    [DllImport(Dll)] public static extern uint FPDFImageObj_GetImageDataRaw(IntPtr image, byte[]? buffer, uint length);
    [DllImport(Dll)] public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr buffer, int stride);
    [DllImport(Dll)] public static extern int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
    [DllImport(Dll)] public static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    [DllImport(Dll)] public static extern uint FPDF_GetMetaText(IntPtr doc, [MarshalAs(UnmanagedType.LPStr)] string tag, byte[]? buffer, uint length);
    [DllImport(Dll)] public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int x, int y, int width, int height, int rotate, int flags);
}
