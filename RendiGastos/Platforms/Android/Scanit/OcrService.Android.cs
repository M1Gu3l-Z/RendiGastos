#if ANDROID
using System.Diagnostics;
using Android.Graphics;
using RendiGastos.Scanit.Modelos;
using Xamarin.Google.MLKit.Vision.Common;
using Xamarin.Google.MLKit.Vision.Text;
using Xamarin.Google.MLKit.Vision.Text.Latin;

namespace RendiGastos.Scanit.Servicios;

public partial class OcrService
{
    /// <summary>
    /// Nombre del motor OCR nativo en Android.
    /// </summary>
    protected virtual string GetPlatformEngineName() => "Google ML Kit Text Recognition v2 (Android)";

    /// <summary>
    /// Ejecuta Google ML Kit Text Recognition v2 sobre los bytes de imagen en Android.
    /// </summary>
    protected virtual async Task<OcrResult> RecognizePlatformBytesAsync(
        byte[] imageBytes,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var bitmap = await Task.Run(
                () => BitmapFactory.DecodeByteArray(imageBytes, 0, imageBytes.Length),
                cancellationToken).ConfigureAwait(false);

            if (bitmap is null)
            {
                return OcrResult.Failure("No se pudo decodificar el Bitmap para Google ML Kit.", EngineName);
            }

            using var inputImage = InputImage.FromBitmap(bitmap, 0);
            using var recognizer = TextRecognition.GetClient(TextRecognizerOptions.DefaultOptions);

            var visionText = await AwaitMlKitTaskAsync<Text>(recognizer.Process(inputImage), cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (visionText is null)
            {
                return OcrResult.Failure("Google ML Kit devolvió un resultado vacío.", EngineName);
            }

            var blocks = new List<OcrBlock>();
            var allLines = new List<OcrLine>();

            if (visionText.TextBlocks is not null)
            {
                foreach (var block in visionText.TextBlocks.OrderBy(b => b.BoundingBox?.Top ?? 0).ThenBy(b => b.BoundingBox?.Left ?? 0))
                {
                    if (block is null)
                    {
                        continue;
                    }

                    var blockLines = new List<OcrLine>();
                    if (block.Lines is not null)
                    {
                        foreach (var line in block.Lines.OrderBy(l => l.BoundingBox?.Top ?? 0).ThenBy(l => l.BoundingBox?.Left ?? 0))
                        {
                            if (line is null || string.IsNullOrWhiteSpace(line.Text))
                            {
                                continue;
                            }

                            var words = new List<OcrWord>();
                            if (line.Elements is not null)
                            {
                                foreach (var element in line.Elements)
                                {
                                    if (element is null || string.IsNullOrWhiteSpace(element.Text))
                                    {
                                        continue;
                                    }

                                    words.Add(new OcrWord
                                    {
                                        Text = element.Text,
                                        Confidence = NormalizeConfidence(element.Confidence),
                                        BoundingBox = ToBoundingBox(element.BoundingBox)
                                    });
                                }
                            }

                            var lineConfidence = line.Confidence > 0
                                ? NormalizeConfidence(line.Confidence)
                                : (words.Count > 0 ? words.Average(w => w.Confidence) : 0.90);

                            var ocrLine = new OcrLine
                            {
                                Text = line.Text.Trim(),
                                Confidence = lineConfidence,
                                BoundingBox = ToBoundingBox(line.BoundingBox),
                                Words = words
                            };

                            blockLines.Add(ocrLine);
                            allLines.Add(ocrLine);
                        }
                    }

                    var blockConfidence = blockLines.Count > 0
                        ? blockLines.Average(l => l.Confidence)
                        : 0.90;

                    blocks.Add(new OcrBlock
                    {
                        Text = block.Text?.Trim() ?? string.Join(Environment.NewLine, blockLines.Select(l => l.Text)),
                        Confidence = blockConfidence,
                        BoundingBox = ToBoundingBox(block.BoundingBox),
                        Lines = blockLines
                    });
                }
            }

            // Ordenamos las líneas globales de arriba hacia abajo respetando separación de columnas
            var orderedLines = MergeAndOrderOcrLines(allLines);
            var fullText = orderedLines.Count > 0
                ? string.Join(Environment.NewLine, orderedLines.Select(l => l.Text))
                : (visionText.GetText() ?? string.Empty);

            var overallConfidence = orderedLines.Count > 0
                ? orderedLines.Average(l => l.Confidence)
                : 0.0;

            return OcrResult.Success(
                fullText,
                orderedLines,
                blocks,
                overallConfidence,
                EngineName,
                _options.PreferredLanguage,
                stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            return OcrResult.Failure("El reconocimiento con Google ML Kit fue cancelado.", EngineName);
        }
        catch (Exception ex)
        {
            return OcrResult.Failure($"Error en Google ML Kit OCR: {ex.Message}", EngineName);
        }
    }

    private static double NormalizeConfidence(float rawConfidence) =>
        rawConfidence <= 0f ? 0.90 : Math.Clamp(rawConfidence, 0.0, 1.0);

    private static OcrBoundingBox ToBoundingBox(Android.Graphics.Rect? rect) =>
        rect is null
            ? default
            : new OcrBoundingBox(rect.Left, rect.Top, rect.Width(), rect.Height());

    private static async Task<TResult?> AwaitMlKitTaskAsync<TResult>(
        Android.Gms.Tasks.Task gmsTask,
        CancellationToken cancellationToken)
        where TResult : Java.Lang.Object
    {
        var tcs = new TaskCompletionSource<Java.Lang.Object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new GmsTaskCompletionListener(tcs);
        gmsTask.AddOnSuccessListener(listener);
        gmsTask.AddOnFailureListener(listener);
        gmsTask.AddOnCanceledListener(listener);

        await using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        var rawResult = await tcs.Task.ConfigureAwait(false);
        return rawResult as TResult;
    }

    private sealed class GmsTaskCompletionListener(TaskCompletionSource<Java.Lang.Object?> tcs)
        : Java.Lang.Object,
          Android.Gms.Tasks.IOnSuccessListener,
          Android.Gms.Tasks.IOnFailureListener,
          Android.Gms.Tasks.IOnCanceledListener
    {
        public void OnSuccess(Java.Lang.Object? result) => tcs.TrySetResult(result);

        public void OnFailure(Java.Lang.Exception e) =>
            tcs.TrySetException(new InvalidOperationException(e.Message ?? "Error en tarea Google ML Kit.", e));

        public void OnCanceled() => tcs.TrySetCanceled();
    }
}
#endif
