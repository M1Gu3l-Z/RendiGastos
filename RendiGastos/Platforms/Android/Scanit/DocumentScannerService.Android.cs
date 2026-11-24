#if ANDROID
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Pdf;
using Android.OS;
using Google.MLKit.Vision.Documentscanner;
using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Servicios;

public partial class DocumentScannerService
{
    /// <summary>
    /// Inicia el escáner nativo de documentos de Google ML Kit (con detección de bordes, recorte y ajuste de perspectiva)
    /// o recurre automáticamente a la cámara estándar si Google Play Services no está disponible en el dispositivo.
    /// </summary>
    protected virtual async Task<ScanResult> ScanFromPlatformCameraAsync(
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            var currentActivity = Platform.CurrentActivity;
            if (currentActivity is null)
            {
                return await CaptureWithMediaPickerFallbackAsync(options, cancellationToken).ConfigureAwait(false);
            }

            var scannedUris = await DocumentScannerActivityBridge.StartScanAsync(currentActivity, cancellationToken).ConfigureAwait(false);
            if (scannedUris is null)
            {
                // El usuario canceló el escáner nativo
                return ScanResult.Cancelled(ScanSource.DocumentScanner);
            }

            if (scannedUris.Count == 0)
            {
                // Si el escáner ML Kit no pudo iniciarse (ej. emulador sin Play Services), usamos MediaPicker como respaldo
                return await CaptureWithMediaPickerFallbackAsync(options, cancellationToken).ConfigureAwait(false);
            }

            var outputDir = System.IO.Path.Combine(FileSystem.CacheDirectory, "scanit_mlkit_pages");
            Directory.CreateDirectory(outputDir);

            var pagePaths = new List<string>();
            byte[]? firstPageProcessedBytes = null;
            string? firstPageOriginalPath = null;
            int width = 0, height = 0;

            for (var i = 0; i < scannedUris.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var uri = scannedUris[i];
                await using var inputStream = currentActivity.ContentResolver?.OpenInputStream(uri);
                if (inputStream is null)
                {
                    continue;
                }

                using var ms = new MemoryStream();
                await inputStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
                var rawBytes = ms.ToArray();

                var origPath = System.IO.Path.Combine(outputDir, $"mlkit_orig_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_p{i + 1}.jpg");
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

            if (pagePaths.Count == 0)
            {
                return ScanResult.Failure("No se pudieron leer las páginas escaneadas desde Google ML Kit.", "MLKIT_READ_ERROR");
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
        catch (System.OperationCanceledException)
        {
            return ScanResult.Cancelled(ScanSource.DocumentScanner);
        }
        catch
        {
            return await CaptureWithMediaPickerFallbackAsync(options, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Renderiza la primera página de un archivo PDF a imagen JPEG usando <see cref="PdfRenderer"/> nativo de Android.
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

                using var file = new Java.IO.File(pdfFilePath);
                using var descriptor = ParcelFileDescriptor.Open(file, ParcelFileMode.ReadOnly);
                if (descriptor is null)
                {
                    return null;
                }

                using var renderer = new PdfRenderer(descriptor);
                if (renderer.PageCount <= 0)
                {
                    return null;
                }

                using var page = renderer.OpenPage(0);
                if (page is null)
                {
                    return null;
                }

                var targetEdge = maxLongEdgePx > 0 ? maxLongEdgePx : 2000;
                var scale = (float)targetEdge / Math.Max(page.Width, page.Height);
                var renderWidth = Math.Max(1, (int)(page.Width * scale));
                var renderHeight = Math.Max(1, (int)(page.Height * scale));

                using var bitmap = Bitmap.CreateBitmap(renderWidth, renderHeight, Bitmap.Config.Argb8888!);
                if (bitmap is null)
                {
                    return null;
                }

                using (var canvas = new Canvas(bitmap))
                {
                    canvas.DrawColor(global::Android.Graphics.Color.White);
                }

                page.Render(bitmap, null, null, PdfRenderMode.ForDisplay);

                using var outStream = new MemoryStream();
                bitmap.Compress(Bitmap.CompressFormat.Jpeg!, 92, outStream);
                return outStream.ToArray();
            }
            catch
            {
                return null;
            }
        }, cancellationToken);
    }
}

/// <summary>
/// Puente directo sobre <c>MainActivity</c> para iniciar el IntentSender de Google ML Kit Document Scanner
/// sin apilar una actividad intermedia que provoque recreaciones de ventana al rotar entre cámara y tablet.
/// </summary>
internal sealed class DocumentScannerActivityBridge : Java.Lang.Object, Android.Gms.Tasks.IOnSuccessListener, Android.Gms.Tasks.IOnFailureListener
{
    private const int DocumentScanRequestCode = 9412;
    private static TaskCompletionSource<IReadOnlyList<Android.Net.Uri>?>? _pendingScanTcs;
    private static DocumentScannerActivityBridge? _activeBridge;
    private static long _intentLaunchedAtMs;
    private readonly Activity _activity;

    private DocumentScannerActivityBridge(Activity activity)
    {
        _activity = activity;
    }

    public static async Task<IReadOnlyList<Android.Net.Uri>?> StartScanAsync(
        Activity parentActivity,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<Android.Net.Uri>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingScanTcs = tcs;

        await using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            try
            {
                var scannerOptions = new GmsDocumentScannerOptions.Builder()
                    .SetScannerMode(GmsDocumentScannerOptions.ScannerModeFull)
                    .SetGalleryImportAllowed(true)
                    .SetPageLimit(5)
                    .SetResultFormats(GmsDocumentScannerOptions.ResultFormatJpeg)
                    .Build();

                _activeBridge = new DocumentScannerActivityBridge(parentActivity);
                var scanner = GmsDocumentScanning.GetClient(scannerOptions);
                scanner.GetStartScanIntent(parentActivity)
                    .AddOnSuccessListener(_activeBridge)
                    .AddOnFailureListener(_activeBridge);
            }
            catch
            {
                // Devuelve lista vacía para activar el respaldo con MediaPicker
                _pendingScanTcs?.TrySetResult([]);
            }
        }).ConfigureAwait(false);

        return await tcs.Task.ConfigureAwait(false);
    }

    public void OnSuccess(Java.Lang.Object? result)
    {
        try
        {
            var intentSender = (result as IntentSender)
                ?? (result is not null ? Android.Runtime.Extensions.JavaCast<IntentSender>(result) : null);

            if (intentSender is not null)
            {
                _intentLaunchedAtMs = SystemClock.ElapsedRealtime();
                _activity.StartIntentSenderForResult(intentSender, DocumentScanRequestCode, null, 0, 0, 0);
            }
            else
            {
                _pendingScanTcs?.TrySetResult([]);
            }
        }
        catch
        {
            _pendingScanTcs?.TrySetResult([]);
        }
    }

    public void OnFailure(Java.Lang.Exception e)
    {
        // Si ML Kit Document Scanner falla al iniciar (ej. sin Google Play Services), devolvemos [] para activar fallback
        _pendingScanTcs?.TrySetResult([]);
    }

    public static void HandleActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != DocumentScanRequestCode)
        {
            return;
        }

        _activeBridge = null;

        try
        {
            if (resultCode == Result.Ok && data is not null)
            {
                var scanResult = GmsDocumentScanningResult.FromActivityResultIntent(data);
                var uris = new List<Android.Net.Uri>();
                if (scanResult?.Pages is not null)
                {
                    foreach (var page in scanResult.Pages)
                    {
                        if (page?.ImageUri is not null)
                        {
                            uris.Add(page.ImageUri);
                        }
                    }
                }

                _pendingScanTcs?.TrySetResult(uris);
            }
            else
            {
                // Si la actividad de ML Kit se cerró automáticamente en menos de 900 ms sin interacción,
                // significa que el módulo de Play Services no estaba listo o no es compatible en el emulador/dispositivo.
                // En ese caso devolvemos [] para abrir automáticamente la cámara estándar con MediaPicker.
                var elapsedMs = SystemClock.ElapsedRealtime() - _intentLaunchedAtMs;
                if (_intentLaunchedAtMs > 0 && elapsedMs < 900)
                {
                    _pendingScanTcs?.TrySetResult([]);
                }
                else
                {
                    // Cancelado manualmente por el usuario
                    _pendingScanTcs?.TrySetResult(null);
                }
            }
        }
        catch
        {
            _pendingScanTcs?.TrySetResult([]);
        }
    }
}
#endif
