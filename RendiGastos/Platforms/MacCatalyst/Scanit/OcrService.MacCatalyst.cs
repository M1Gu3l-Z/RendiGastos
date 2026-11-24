#if MACCATALYST
using System.Diagnostics;
using CoreGraphics;
using Foundation;
using RendiGastos.Scanit.Modelos;
using UIKit;
using Vision;

namespace RendiGastos.Scanit.Servicios;

public partial class OcrService
{
    /// <summary>
    /// Nombre del motor OCR nativo en iOS y MacCatalyst.
    /// </summary>
    protected virtual string GetPlatformEngineName() => "Apple Vision (VNRecognizeTextRequest - Accurate)";

    /// <summary>
    /// Ejecuta <see cref="VNRecognizeTextRequest"/> en modo <see cref="VNRequestTextRecognitionLevel.Accurate"/>
    /// con corrección de idioma <c>es-ES</c> sobre los bytes de imagen.
    /// </summary>
    protected virtual Task<OcrResult> RecognizePlatformBytesAsync(
        byte[] imageBytes,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var data = NSData.FromArray(imageBytes);
                using var uiImage = UIImage.LoadFromData(data);
                var cgImage = uiImage?.CGImage;
                if (cgImage is null)
                {
                    return OcrResult.Failure("No se pudo obtener CGImage para Apple Vision.", EngineName);
                }

                var imgWidth = (float)cgImage.Width;
                var imgHeight = (float)cgImage.Height;

                NSError? requestError = null;
                var recognizedLines = new List<OcrLine>();

                using var request = new VNRecognizeTextRequest((req, err) =>
                {
                    if (err is not null)
                    {
                        requestError = err;
                        return;
                    }

                    var observations = req.GetResults<VNRecognizedTextObservation>();
                    if (observations is null)
                    {
                        return;
                    }

                    foreach (var observation in observations)
                    {
                        var candidate = observation?.TopCandidates(1)?.FirstOrDefault();
                        if (candidate is null || string.IsNullOrWhiteSpace(candidate.String))
                        {
                            continue;
                        }

                        // Vision usa coordenadas normalizadas (0..1) con origen en la esquina inferior izquierda
                        var normBox = observation!.BoundingBox;
                        var x = (float)normBox.X * imgWidth;
                        var y = (float)(1.0 - normBox.Y - normBox.Height) * imgHeight;
                        var w = (float)normBox.Width * imgWidth;
                        var h = (float)normBox.Height * imgHeight;
                        var lineBox = new OcrBoundingBox(x, y, w, h);

                        var confidence = Math.Clamp((double)candidate.Confidence, 0.0, 1.0);
                        var text = candidate.String.Trim();

                        var words = text
                            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Select(wordText => new OcrWord
                            {
                                Text = wordText,
                                Confidence = confidence,
                                BoundingBox = lineBox
                            })
                            .ToList();

                        recognizedLines.Add(new OcrLine
                        {
                            Text = text,
                            Confidence = confidence,
                            BoundingBox = lineBox,
                            Words = words
                        });
                    }
                });

                request.RecognitionLevel = VNRequestTextRecognitionLevel.Accurate;
                request.UsesLanguageCorrection = true;
                request.RecognitionLanguages = [_options.PreferredLanguage, "es-ES", "es", "en-US"];

                using var handler = new VNImageRequestHandler(cgImage, new NSDictionary());
                var performed = handler.Perform([request], out var performError);
                stopwatch.Stop();

                if (!performed || performError is not null || requestError is not null)
                {
                    var errDescription = performError?.LocalizedDescription
                        ?? requestError?.LocalizedDescription
                        ?? "Fallo desconocido en VNImageRequestHandler.";
                    return OcrResult.Failure($"Apple Vision OCR falló: {errDescription}", EngineName);
                }

                var orderedLines = MergeAndOrderOcrLines(recognizedLines);
                var fullText = string.Join(Environment.NewLine, orderedLines.Select(l => l.Text));
                var overallConfidence = orderedLines.Count > 0
                    ? orderedLines.Average(l => l.Confidence)
                    : 0.0;

                var blocks = orderedLines.Count > 0
                    ? new List<OcrBlock>
                    {
                        new()
                        {
                            Text = fullText,
                            Confidence = overallConfidence,
                            BoundingBox = new OcrBoundingBox(0, 0, imgWidth, imgHeight),
                            Lines = orderedLines
                        }
                    }
                    : [];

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
                return OcrResult.Failure("El reconocimiento con Apple Vision fue cancelado.", EngineName);
            }
            catch (Exception ex)
            {
                return OcrResult.Failure($"Error en Apple Vision OCR: {ex.Message}", EngineName);
            }
        }, cancellationToken);
    }
}
#endif
