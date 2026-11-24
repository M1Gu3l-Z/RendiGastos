#if WINDOWS
using System.Runtime.InteropServices.WindowsRuntime;
using RendiGastos.Scanit.Modelos;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace RendiGastos.Scanit.Servicios;

public partial class DocumentScannerService
{
    /// <summary>
    /// En Windows utiliza la captura de cámara vía <see cref="MediaPicker"/> cuando hay cámara disponible,
    /// aplicando recorte automático de bordes y preprocesamiento en <see cref="ImagePreprocessorService"/>.
    /// </summary>
    protected virtual async Task<ScanResult> ScanFromPlatformCameraAsync(
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken)
    {
        return await CaptureWithMediaPickerFallbackAsync(options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Renderiza la primera página de un archivo PDF a imagen utilizando <see cref="PdfDocument"/> nativo de Windows.
    /// </summary>
    protected virtual async Task<byte[]?> RenderPdfFirstPageAsync(
        string pdfFilePath,
        byte[] pdfBytes,
        int maxLongEdgePx,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var pdfStream = new InMemoryRandomAccessStream();
            await pdfStream.WriteAsync(pdfBytes.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
            pdfStream.Seek(0);

            var pdfDoc = await PdfDocument.LoadFromStreamAsync(pdfStream).AsTask(cancellationToken).ConfigureAwait(false);
            if (pdfDoc is null || pdfDoc.PageCount == 0)
            {
                return null;
            }

            using var page = pdfDoc.GetPage(0);
            var targetEdge = maxLongEdgePx > 0 ? maxLongEdgePx : 2000;
            var size = page.Size;
            var scale = targetEdge / Math.Max(size.Width, size.Height);

            var renderOptions = new PdfPageRenderOptions
            {
                DestinationWidth = Math.Max(1u, (uint)Math.Round(size.Width * scale)),
                DestinationHeight = Math.Max(1u, (uint)Math.Round(size.Height * scale)),
                BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255)
            };

            using var outStream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(outStream, renderOptions).AsTask(cancellationToken).ConfigureAwait(false);

            outStream.Seek(0);
            var outBytes = new byte[outStream.Size];
            await outStream.ReadAsync(outBytes.AsBuffer(), (uint)outBytes.Length, InputStreamOptions.None)
                .AsTask(cancellationToken).ConfigureAwait(false);

            return outBytes;
        }
        catch
        {
            return null;
        }
    }
}
#endif
