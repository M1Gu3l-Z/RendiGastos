#if MACCATALYST
using CoreGraphics;
using Foundation;
using RendiGastos.Scanit.Modelos;
using UIKit;
using VisionKit;

namespace RendiGastos.Scanit.Servicios;

public partial class DocumentScannerService
{
    /// <summary>
    /// Inicia el escáner nativo de documentos <see cref="VNDocumentCameraViewController"/> de VisionKit en iOS/MacCatalyst
    /// (con detección de bordes y recorte de perspectiva), o usa <see cref="MediaPicker"/> si no está soportado.
    /// </summary>
    protected virtual async Task<ScanResult> ScanFromPlatformCameraAsync(
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken)
    {
        if (!VNDocumentCameraViewController.Supported)
        {
            return await CaptureWithMediaPickerFallbackAsync(options, cancellationToken).ConfigureAwait(false);
        }

        var tcs = new TaskCompletionSource<IReadOnlyList<byte[]>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            var hostController = Platform.GetCurrentUIViewController();
            if (hostController is null)
            {
                tcs.TrySetResult([]);
                return;
            }

            var scannerVc = new VNDocumentCameraViewController();
            scannerVc.Delegate = new DocumentCameraDelegate(tcs);
            hostController.PresentViewController(scannerVc, true, null);
        }).ConfigureAwait(false);

        var pageByteList = await tcs.Task.ConfigureAwait(false);
        if (pageByteList is null)
        {
            return ScanResult.Cancelled(ScanSource.DocumentScanner);
        }

        if (pageByteList.Count == 0)
        {
            return await CaptureWithMediaPickerFallbackAsync(options, cancellationToken).ConfigureAwait(false);
        }

        var outputDir = Path.Combine(FileSystem.CacheDirectory, "scanit_visionkit_pages");
        Directory.CreateDirectory(outputDir);

        var pagePaths = new List<string>();
        byte[]? firstPageProcessedBytes = null;
        string? firstPageOriginalPath = null;
        int width = 0, height = 0;

        for (var i = 0; i < pageByteList.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rawBytes = pageByteList[i];
            var origPath = Path.Combine(outputDir, $"vk_orig_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_p{i + 1}.jpg");
            await File.WriteAllBytesAsync(origPath, rawBytes, cancellationToken).ConfigureAwait(false);
            firstPageOriginalPath ??= origPath;

            var preprocessed = await _imagePreprocessor.PreprocessFileAsync(origPath, options, cancellationToken).ConfigureAwait(false);
            if (preprocessed.IsSuccess && preprocessed.Value?.ProcessedImagePath is not null)
            {
                pagePaths.Add(preprocessed.Value.ProcessedImagePath);
                if (firstPageProcessedBytes is null)
                {
                    firstPageProcessedBytes = preprocessed.Value.ImageBytes ?? rawBytes;
                    width = preprocessed.Value.Width;
                    height = preprocessed.Value.Height;
                }
            }
            else
            {
                pagePaths.Add(origPath);
                firstPageProcessedBytes ??= rawBytes;
            }
        }

        return ScanResult.Success(
            ScanSource.DocumentScanner,
            pagePaths[0],
            firstPageProcessedBytes,
            firstPageOriginalPath ?? pagePaths[0],
            pagePaths,
            width,
            height,
            "image/jpeg");
    }

    /// <summary>
    /// Renderiza la primera página de un archivo PDF a imagen JPEG usando <see cref="CGPDFDocument"/> en iOS/MacCatalyst.
    /// </summary>
    protected virtual Task<byte[]?> RenderPdfFirstPageAsync(
        string pdfFilePath,
        byte[] pdfBytes,
        int maxLongEdgePx,
        CancellationToken cancellationToken)
    {
        return Task.Run<byte[]?>(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var pdfDoc = CGPDFDocument.FromFile(pdfFilePath);
                if (pdfDoc is null || pdfDoc.Pages <= 0)
                {
                    return null;
                }

                using var page = pdfDoc.GetPage(1);
                if (page is null)
                {
                    return null;
                }

                var pageRect = page.GetBoxRect(CGPDFBox.Media);
                var targetEdge = maxLongEdgePx > 0 ? maxLongEdgePx : 2000;
                var scale = (nfloat)(targetEdge / Math.Max((double)pageRect.Width, (double)pageRect.Height));
                var targetSize = new CGSize(Math.Max(1.0, pageRect.Width * scale), Math.Max(1.0, pageRect.Height * scale));

                var format = UIGraphicsImageRendererFormat.DefaultFormat;
                format.Scale = 1.0f;
                format.Opaque = true;

                using var renderer = new UIGraphicsImageRenderer(targetSize, format);
                using var renderedImage = renderer.CreateImage(ctx =>
                {
                    var cgContext = ctx.CGContext;
                    UIColor.White.SetFill();
                    cgContext.FillRect(new CGRect(CGPoint.Empty, targetSize));

                    cgContext.SaveState();
                    cgContext.TranslateCTM(0, targetSize.Height);
                    cgContext.ScaleCTM(scale, -scale);
                    cgContext.DrawPDFPage(page);
                    cgContext.RestoreState();
                });

                using var jpeg = renderedImage.AsJPEG(0.92f);
                return jpeg?.ToArray();
            }
            catch
            {
                return null;
            }
        }, cancellationToken);
    }

    private sealed class DocumentCameraDelegate(TaskCompletionSource<IReadOnlyList<byte[]>?> tcs)
        : VNDocumentCameraViewControllerDelegate
    {
        public override void DidFinish(VNDocumentCameraViewController controller, VNDocumentCameraScan scan)
        {
            var pages = new List<byte[]>();
            try
            {
                var count = (int)scan.PageCount;
                for (nuint i = 0; i < (nuint)count; i++)
                {
                    using var img = scan.GetImage(i);
                    using var jpeg = img?.AsJPEG(0.92f);
                    if (jpeg is not null)
                    {
                        pages.Add(jpeg.ToArray());
                    }
                }
            }
            finally
            {
                controller.DismissViewController(true, () => tcs.TrySetResult(pages));
            }
        }

        public override void DidCancel(VNDocumentCameraViewController controller)
        {
            controller.DismissViewController(true, () => tcs.TrySetResult(null));
        }

        public override void DidFail(VNDocumentCameraViewController controller, NSError error)
        {
            controller.DismissViewController(true, () => tcs.TrySetResult([]));
        }
    }
}
#endif
