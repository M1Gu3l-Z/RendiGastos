#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using RendiGastos.Scanit.Modelos;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using OcrLine = RendiGastos.Scanit.Modelos.OcrLine;
using OcrResult = RendiGastos.Scanit.Modelos.OcrResult;
using OcrWord = RendiGastos.Scanit.Modelos.OcrWord;

namespace RendiGastos.Scanit.Servicios;

public partial class OcrService
{
    /// <summary>
    /// Nombre del motor OCR nativo en Windows.
    /// </summary>
    protected virtual string GetPlatformEngineName() => "Windows.Media.Ocr (Native WinRT)";

    /// <summary>
    /// Ejecuta el motor nativo <see cref="OcrEngine"/> de Windows sobre los bytes de imagen.
    /// </summary>
    protected virtual async Task<OcrResult> RecognizePlatformBytesAsync(
        byte[] imageBytes,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(imageBytes.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied).AsTask(cancellationToken).ConfigureAwait(false);

            var ocrEngine = CreateBestWindowsOcrEngine(_options.PreferredLanguage);
            if (ocrEngine is null)
            {
                return OcrResult.Failure(
                    "No se encontró un paquete de idioma OCR instalado en Windows. Verifica que el paquete de idioma Español o Inglés esté instalado en Configuración de Windows > Hora e idioma > Idioma.",
                    EngineName);
            }

            var winResult = await ocrEngine.RecognizeAsync(softwareBitmap).AsTask(cancellationToken).ConfigureAwait(false);
            if (winResult is null || winResult.Lines is null)
            {
                stopwatch.Stop();
                return OcrResult.Failure("El motor Windows.Media.Ocr no devolvió resultados.", EngineName);
            }

            var rawLines = ExtractOcrLinesFromWinResult(winResult);
            var orderedLines = MergeAndOrderOcrLines(rawLines).ToList();

            // Si la imagen tiene baja resolución (< 1100 px en su lado mayor), ejecutamos una pasada rápida a escala 1.5x
            // para recuperar títulos sobre fondos grises o textos pequeños que a 1.0x hayan sufrido aliasing.
            var maxDimension = Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
            if (maxDimension is > 0 and < 1100)
            {
                try
                {
                    var upscaleTransform = new BitmapTransform
                    {
                        ScaledWidth = (uint)Math.Round(decoder.OrientedPixelWidth * 1.5),
                        ScaledHeight = (uint)Math.Round(decoder.OrientedPixelHeight * 1.5),
                        InterpolationMode = BitmapInterpolationMode.Fant
                    };

                    using var upscaledBitmap = await decoder.GetSoftwareBitmapAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Premultiplied,
                        upscaleTransform,
                        ExifOrientationMode.RespectExifOrientation,
                        ColorManagementMode.DoNotColorManage).AsTask(cancellationToken).ConfigureAwait(false);

                    var upscaledWinResult = await ocrEngine.RecognizeAsync(upscaledBitmap).AsTask(cancellationToken).ConfigureAwait(false);
                    if (upscaledWinResult?.Lines is not null)
                    {
                        var upscaledMerged = MergeAndOrderOcrLines(ExtractOcrLinesFromWinResult(upscaledWinResult));
                        var existingTexts = new HashSet<string>(orderedLines.Select(l => l.Text.Trim()), StringComparer.OrdinalIgnoreCase);
                        foreach (var extraLine in upscaledMerged)
                        {
                            if (!string.IsNullOrWhiteSpace(extraLine.Text) && existingTexts.Add(extraLine.Text.Trim()))
                            {
                                orderedLines.Add(extraLine);
                            }
                        }
                    }
                }
                catch
                {
                    // Continuar con las líneas de la primera pasada si el reescalado opcional falla
                }
            }

            stopwatch.Stop();
            var fullText = string.Join(Environment.NewLine, orderedLines.Select(l => l.Text));
            var confidence = orderedLines.Count > 0 ? 0.90 : 0.0;

            var blocks = orderedLines.Count > 0
                ? new List<OcrBlock>
                {
                    new()
                    {
                        Text = fullText,
                        Confidence = confidence,
                        BoundingBox = ComputeLinesBoundingBox(orderedLines),
                        Lines = orderedLines
                    }
                }
                : [];

            return OcrResult.Success(
                fullText,
                orderedLines,
                blocks,
                confidence,
                EngineName,
                ocrEngine.RecognizerLanguage?.LanguageTag ?? _options.PreferredLanguage,
                stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            return OcrResult.Failure("El reconocimiento OCR en Windows fue cancelado.", EngineName);
        }
        catch (Exception ex)
        {
            return OcrResult.Failure($"Error en Windows.Media.Ocr: {ex.Message}", EngineName);
        }
    }

    private static OcrEngine? CreateBestWindowsOcrEngine(string preferredLanguage)
    {
        string[] candidateTags = [preferredLanguage, "es-PE", "es-ES", "es-MX", "es", "en-US"];
        foreach (var tag in candidateTags.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var lang = new Language(tag);
                if (OcrEngine.IsLanguageSupported(lang))
                {
                    var engine = OcrEngine.TryCreateFromLanguage(lang);
                    if (engine is not null)
                    {
                        return engine;
                    }
                }
            }
            catch
            {
                // Continuar con el siguiente idioma candidato
            }
        }

        return OcrEngine.TryCreateFromUserProfileLanguages();
    }

    private static OcrBoundingBox ComputeLineBoundingBox(IReadOnlyList<OcrWord> words)
    {
        if (words.Count == 0)
        {
            return default;
        }

        var minX = words.Min(w => w.BoundingBox.X);
        var minY = words.Min(w => w.BoundingBox.Y);
        var maxRight = words.Max(w => w.BoundingBox.Right);
        var maxBottom = words.Max(w => w.BoundingBox.Bottom);
        return new OcrBoundingBox(minX, minY, maxRight - minX, maxBottom - minY);
    }

    private static OcrBoundingBox ComputeLinesBoundingBox(IReadOnlyList<OcrLine> lines)
    {
        if (lines.Count == 0)
        {
            return default;
        }

        var minX = lines.Min(l => l.BoundingBox.X);
        var minY = lines.Min(l => l.BoundingBox.Y);
        var maxRight = lines.Max(l => l.BoundingBox.Right);
        var maxBottom = lines.Max(l => l.BoundingBox.Bottom);
        return new OcrBoundingBox(minX, minY, maxRight - minX, maxBottom - minY);
    }

    private static List<OcrLine> ExtractOcrLinesFromWinResult(Windows.Media.Ocr.OcrResult winResult)
    {
        var rawLines = new List<OcrLine>();
        if (winResult.Lines is null)
        {
            return rawLines;
        }

        foreach (var winLine in winResult.Lines)
        {
            if (winLine is null || string.IsNullOrWhiteSpace(winLine.Text))
            {
                continue;
            }

            var words = new List<OcrWord>();
            if (winLine.Words is not null)
            {
                foreach (var w in winLine.Words)
                {
                    if (w is null || string.IsNullOrWhiteSpace(w.Text))
                    {
                        continue;
                    }

                    var r = w.BoundingRect;
                    words.Add(new OcrWord
                    {
                        Text = w.Text,
                        Confidence = 0.90,
                        BoundingBox = new OcrBoundingBox((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height)
                    });
                }
            }

            var lineBox = ComputeLineBoundingBox(words);
            rawLines.Add(new OcrLine
            {
                Text = winLine.Text.Trim(),
                Confidence = 0.90,
                BoundingBox = lineBox,
                Words = words
            });
        }

        return rawLines;
    }
}
#endif
