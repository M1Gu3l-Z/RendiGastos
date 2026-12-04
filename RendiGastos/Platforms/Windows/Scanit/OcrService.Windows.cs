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

            // Si la imagen tiene baja resolución (< 1100 px en su lado mayor) o es un ticket térmico angosto (< 800 px en su lado menor),
            // ejecutamos una pasada controlada a escala hasta 1.5x respetando OcrEngine.MaxImageDimension para recuperar
            // textos pequeños o importes de columna derecha que a 1.0x hayan sufrido aliasing o pérdida.
            var origWidth = decoder.OrientedPixelWidth;
            var origHeight = decoder.OrientedPixelHeight;
            var maxDimension = Math.Max(origWidth, origHeight);
            var minDimension = Math.Min(origWidth, origHeight);
            var engineMaxDim = OcrEngine.MaxImageDimension > 0 ? OcrEngine.MaxImageDimension : 2600u;

            if ((maxDimension is > 0 and < 1100) || (minDimension is > 0 and < 800))
            {
                var scale = Math.Min(1.5, (double)engineMaxDim / maxDimension);
                if (scale >= 1.15)
                {
                    try
                    {
                        var scaledWidth = Math.Min(engineMaxDim, Math.Max(1u, (uint)Math.Round(origWidth * scale)));
                        var scaledHeight = Math.Min(engineMaxDim, Math.Max(1u, (uint)Math.Round(origHeight * scale)));
                        var effectiveScaleX = (float)scaledWidth / origWidth;
                        var effectiveScaleY = (float)scaledHeight / origHeight;

                        var upscaleTransform = new BitmapTransform
                        {
                            ScaledWidth = scaledWidth,
                            ScaledHeight = scaledHeight,
                            InterpolationMode = BitmapInterpolationMode.Cubic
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
                            var upscaledMerged = MergeAndOrderOcrLines(ExtractOcrLinesFromWinResult(upscaledWinResult))
                                .Select(line => RescaleOcrLine(line, effectiveScaleX, effectiveScaleY))
                                .ToList();

                            orderedLines = MergeUpscaledRecoveryLines(orderedLines, upscaledMerged, allowFullLineAdditions: true);
                        }

                        // En tickets térmicos angostos (< 800 px), ejecutar una pasada complementaria de contraste de tinta
                        // sobre el mismo bitmap 1.5x para recuperar precios decimales tenues de columna derecha sin alterar descripciones.
                        if (minDimension is > 0 and < 800)
                        {
                            using var enhancedBitmap = BuildInkEnhancedBitmap(upscaledBitmap);
                            if (enhancedBitmap is not null)
                            {
                                var enhancedWinResult = await ocrEngine.RecognizeAsync(enhancedBitmap).AsTask(cancellationToken).ConfigureAwait(false);
                                if (enhancedWinResult?.Lines is not null)
                                {
                                    var enhancedLines = ExtractOcrLinesFromWinResult(enhancedWinResult)
                                        .Select(line => RescaleOcrLine(line, effectiveScaleX, effectiveScaleY))
                                        .ToList();

                                    orderedLines = MergeUpscaledRecoveryLines(orderedLines, enhancedLines, allowFullLineAdditions: false);
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Continuar con las líneas de la primera pasada si el reescalado opcional falla
                    }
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

    private static OcrLine RescaleOcrLine(OcrLine line, float scaleX, float scaleY)
    {
        var invX = scaleX > 0f ? 1f / scaleX : 1f;
        var invY = scaleY > 0f ? 1f / scaleY : 1f;

        var rescaledWords = line.Words.Select(w => new OcrWord
        {
            Text = w.Text,
            Confidence = w.Confidence,
            BoundingBox = new OcrBoundingBox(
                w.BoundingBox.X * invX,
                w.BoundingBox.Y * invY,
                w.BoundingBox.Width * invX,
                w.BoundingBox.Height * invY)
        }).ToList();

        return new OcrLine
        {
            Text = line.Text,
            Confidence = line.Confidence,
            BoundingBox = new OcrBoundingBox(
                line.BoundingBox.X * invX,
                line.BoundingBox.Y * invY,
                line.BoundingBox.Width * invX,
                line.BoundingBox.Height * invY),
            Words = rescaledWords
        };
    }

    private static SoftwareBitmap? BuildInkEnhancedBitmap(SoftwareBitmap source)
    {
        try
        {
            int w = source.PixelWidth;
            int h = source.PixelHeight;
            if (w < 16 || h < 16)
            {
                return null;
            }

            var pixels = new byte[w * h * 4];
            source.CopyToBuffer(pixels.AsBuffer());

            var gray = new float[w * h];
            for (int i = 0, p = 0; i < gray.Length; i++, p += 4)
            {
                float luma = (0.299f * pixels[p + 2] + 0.587f * pixels[p + 1] + 0.114f * pixels[p]) / 255f;
                gray[i] = MathF.Pow(luma, 2.2f) * 255f;
            }

            var sharp = new float[w * h];
            Array.Copy(gray, sharp, gray.Length);
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    float center = gray[row + x];
                    float avg = (gray[row + x - 1] + gray[row + x + 1] + gray[row - w + x] + gray[row + w + x]) * 0.25f;
                    sharp[row + x] = Math.Clamp(center + 0.8f * (center - avg), 0f, 255f);
                }
            }

            for (int i = 0, p = 0; i < sharp.Length; i++, p += 4)
            {
                byte v = (byte)Math.Clamp(sharp[i], 0f, 255f);
                pixels[p] = pixels[p + 1] = pixels[p + 2] = v;
                pixels[p + 3] = 255;
            }

            return SoftwareBitmap.CreateCopyFromBuffer(
                pixels.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                w,
                h,
                BitmapAlphaMode.Premultiplied);
        }
        catch
        {
            return null;
        }
    }

    private static List<OcrLine> MergeUpscaledRecoveryLines(
        List<OcrLine> baseLines,
        List<OcrLine> upscaledLines,
        bool allowFullLineAdditions)
    {
        if (upscaledLines.Count == 0)
        {
            return baseLines;
        }

        if (baseLines.Count == 0)
        {
            return allowFullLineAdditions ? upscaledLines : baseLines;
        }

        var merged = new List<OcrLine>(baseLines);

        foreach (var upLine in upscaledLines)
        {
            var upText = upLine.Text?.Trim();
            if (string.IsNullOrWhiteSpace(upText))
            {
                continue;
            }

            var upCenterY = upLine.BoundingBox.Y + (upLine.BoundingBox.Height * 0.5f);
            bool upIsNumericRightToken =
                upText.Count(char.IsLetter) <= 2 &&
                (allowFullLineAdditions ? HasExplicitDecimalOrSpacedCentsToken(upText) : HasExplicitDecimalToken(upText));

            int bestIndex = -1;
            float bestDeltaY = float.MaxValue;

            // Si upLine es un importe numérico puro de la columna derecha (ej. "5 70", "19 90", "4.50", "6.00"),
            // priorizar emparejarlo con la línea de descripción/etiqueta a su izquierda en la misma fila Y,
            // evitando que un fragmento ruidoso suelto en la derecha ("s 70", "1990", "600") intercepte la coincidencia.
            if (upIsNumericRightToken)
            {
                for (var idx = 0; idx < merged.Count; idx++)
                {
                    var baseLine = merged[idx];
                    if (baseLine.Text.Count(char.IsLetter) < 2 || upLine.BoundingBox.X <= baseLine.BoundingBox.Right + 10f)
                    {
                        continue;
                    }

                    var baseCenterY = baseLine.BoundingBox.Y + (baseLine.BoundingBox.Height * 0.5f);
                    var tol = Math.Max(10f, Math.Max(baseLine.BoundingBox.Height, upLine.BoundingBox.Height) * 0.80f);
                    var delta = Math.Abs(baseCenterY - upCenterY);
                    if (delta <= tol && delta < bestDeltaY)
                    {
                        bestDeltaY = delta;
                        bestIndex = idx;
                    }
                }
            }

            if (bestIndex < 0 && !upIsNumericRightToken)
            {
                // Si upLine es una línea completa (descripción/etiqueta + posible importe), priorizar coincidencia
                // en la misma columna izquierda X para que un fragmento suelto en la columna derecha ("s 70", "1990")
                // jamás intercepte la fila de la descripción.
                for (var idx = 0; idx < merged.Count; idx++)
                {
                    var baseLine = merged[idx];
                    if (Math.Abs(upLine.BoundingBox.X - baseLine.BoundingBox.X) > 45f)
                    {
                        continue;
                    }

                    var baseCenterY = baseLine.BoundingBox.Y + (baseLine.BoundingBox.Height * 0.5f);
                    var tol = Math.Max(8f, Math.Max(baseLine.BoundingBox.Height, upLine.BoundingBox.Height) * 0.65f);
                    var delta = Math.Abs(baseCenterY - upCenterY);
                    if (delta <= tol && delta < bestDeltaY)
                    {
                        bestDeltaY = delta;
                        bestIndex = idx;
                    }
                }
            }

            if (bestIndex < 0)
            {
                for (var idx = 0; idx < merged.Count; idx++)
                {
                    var baseLine = merged[idx];
                    var baseCenterY = baseLine.BoundingBox.Y + (baseLine.BoundingBox.Height * 0.5f);
                    var tol = Math.Max(8f, Math.Max(baseLine.BoundingBox.Height, upLine.BoundingBox.Height) * 0.65f);
                    var delta = Math.Abs(baseCenterY - upCenterY);
                    if (delta <= tol && delta < bestDeltaY)
                    {
                        bestDeltaY = delta;
                        bestIndex = idx;
                    }
                }
            }

            if (bestIndex >= 0)
            {
                var existing = merged[bestIndex];
                bool sameLeftColumn = Math.Abs(upLine.BoundingBox.X - existing.BoundingBox.X) <= 45f;
                bool isDisjointRightColumn = upLine.BoundingBox.X > existing.BoundingBox.Right + 10f;

                if (sameLeftColumn)
                {
                    // Solo reemplazar en sitio si comparten la misma columna izquierda X,
                    // la línea base aún no tenía importe decimal/centavos espaciados (aunque tenga dosis como "5MG"/"125MG")
                    // y la línea 1.5x recupera un importe explícito al final en la columna derecha.
                    if (allowFullLineAdditions &&
                        !HasExplicitDecimalOrSpacedCentsToken(existing.Text) &&
                        HasExplicitDecimalOrSpacedCentsToken(upText) &&
                        upLine.BoundingBox.Right > existing.BoundingBox.Right + 20f)
                    {
                        merged[bestIndex] = upLine;
                    }
                }
                else if (isDisjointRightColumn)
                {
                    // Jamás sobrescribir una descripción de la columna izquierda con un fragmento de la columna derecha.
                    // Fusionar en la misma fila Y únicamente si el fragmento derecho es un importe explícito con decimales
                    // (o centavos separados por espacio en la pasada 1.5x) y la fila base aún no tiene importe en esa columna.
                    bool hasPriceToken = allowFullLineAdditions
                        ? HasExplicitDecimalOrSpacedCentsToken(upText)
                        : HasExplicitDecimalToken(upText);

                    if (hasPriceToken && !HasExplicitDecimalOrSpacedCentsToken(existing.Text))
                    {
                        var cleanPriceText = TrimTrailingPriceNoise(upText);
                        var combinedMinX = Math.Min(existing.BoundingBox.X, upLine.BoundingBox.X);
                        var combinedMinY = Math.Min(existing.BoundingBox.Y, upLine.BoundingBox.Y);
                        var combinedMaxR = Math.Max(existing.BoundingBox.Right, upLine.BoundingBox.Right);
                        var combinedMaxB = Math.Max(existing.BoundingBox.Bottom, upLine.BoundingBox.Bottom);

                        var combinedWords = new List<OcrWord>(existing.Words.Count + upLine.Words.Count);
                        combinedWords.AddRange(existing.Words);
                        combinedWords.AddRange(upLine.Words);

                        merged[bestIndex] = new OcrLine
                        {
                            Text = $"{existing.Text.TrimEnd()}   {cleanPriceText}",
                            Confidence = (existing.Confidence + upLine.Confidence) / 2.0,
                            BoundingBox = new OcrBoundingBox(
                                combinedMinX,
                                combinedMinY,
                                combinedMaxR - combinedMinX,
                                combinedMaxB - combinedMinY),
                            Words = combinedWords
                        };
                    }
                }
            }
            else if (allowFullLineAdditions)
            {
                // Fila que 1.0x no detectó en absoluto (ej. encabezado sobre fondo gris o línea completa omitida)
                bool duplicateText = merged.Any(m => string.Equals(m.Text.Trim(), upText, StringComparison.OrdinalIgnoreCase));
                if (!duplicateText)
                {
                    merged.Add(upLine);
                }
            }
        }

        return merged
            .OrderBy(l => l.BoundingBox.Y + (l.BoundingBox.Height * 0.5f))
            .ThenBy(l => l.BoundingBox.X)
            .ToList();
    }

    private static string TrimTrailingPriceNoise(string text)
    {
        return text.Trim().TrimEnd('.', ',', ';', '}', ']', ')');
    }

    private static bool HasExplicitDecimalToken(string text)
    {
        var cleaned = TrimTrailingPriceNoise(text);
        for (int i = 1; i < cleaned.Length - 2; i++)
        {
            if ((cleaned[i] == '.' || cleaned[i] == ',') &&
                char.IsAsciiDigit(cleaned[i - 1]) &&
                char.IsAsciiDigit(cleaned[i + 1]) &&
                char.IsAsciiDigit(cleaned[i + 2]) &&
                (i + 3 == cleaned.Length || !char.IsAsciiDigit(cleaned[i + 3])))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExplicitDecimalOrSpacedCentsToken(string text)
    {
        if (HasExplicitDecimalToken(text))
        {
            return true;
        }

        // Centavos separados por espacio típico en tickets térmicos (ej. "5 70", "19 90", "24 24", "30 35")
        var trimmed = TrimTrailingPriceNoise(text);
        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            var last = parts[^1];
            var prev = parts[^2];
            if (last.Length == 2 && last.All(char.IsAsciiDigit) &&
                prev.Length is >= 1 and <= 4 && prev.All(char.IsAsciiDigit))
            {
                return true;
            }
        }

        return false;
    }
}
#endif
