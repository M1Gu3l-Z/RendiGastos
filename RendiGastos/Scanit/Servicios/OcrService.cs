using RendiGastos.Scanit.Configuracion;
using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Servicios;

/// <summary>
/// Implementación multiplataforma del servicio de reconocimiento óptico de caracteres (<see cref="IOcrService"/>).
/// Delega el reconocimiento al motor nativo de cada plataforma (Google ML Kit v2, Apple Vision o Windows.Media.Ocr).
/// </summary>
public partial class OcrService : IOcrService
{
    private readonly OcrScannerOptions _options;
    private readonly IImagePreprocessor _imagePreprocessor;

    /// <summary>
    /// Inicializa una nueva instancia de <see cref="OcrService"/>.
    /// </summary>
    /// <param name="options">Opciones globales de configuración.</param>
    /// <param name="imagePreprocessor">Servicio de preprocesamiento de imágenes.</param>
    public OcrService(OcrScannerOptions options, IImagePreprocessor imagePreprocessor)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _imagePreprocessor = imagePreprocessor ?? throw new ArgumentNullException(nameof(imagePreprocessor));
    }

    /// <inheritdoc />
    public virtual string EngineName => GetPlatformEngineName();

    /// <inheritdoc />
    public virtual async Task<OcrResult> RecognizeFromFileAsync(
        string imagePath,
        bool preprocess = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            {
                return OcrResult.Failure("El archivo de imagen no existe.", EngineName);
            }

            var bytes = await File.ReadAllBytesAsync(imagePath, cancellationToken).ConfigureAwait(false);
            return await RecognizeFromBytesAsync(bytes, preprocess, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OcrResult.Failure("El reconocimiento OCR fue cancelado.", EngineName);
        }
        catch (Exception ex)
        {
            return OcrResult.Failure($"Error al leer el archivo para OCR: {ex.Message}", EngineName);
        }
    }

    /// <inheritdoc />
    public virtual async Task<OcrResult> RecognizeFromBytesAsync(
        byte[] imageBytes,
        bool preprocess = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (imageBytes is null || imageBytes.Length == 0)
            {
                return OcrResult.Failure("Los datos de la imagen están vacíos.", EngineName);
            }

            var bytesToProcess = imageBytes;
            if (preprocess)
            {
                var preprocessed = await _imagePreprocessor.PreprocessBytesAsync(
                    imageBytes,
                    _options.Preprocessing,
                    cancellationToken).ConfigureAwait(false);

                if (preprocessed.IsSuccess && preprocessed.Value is { Length: > 0 })
                {
                    bytesToProcess = preprocessed.Value;
                }
            }

            return await RecognizePlatformBytesAsync(bytesToProcess, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OcrResult.Failure("El reconocimiento OCR fue cancelado.", EngineName);
        }
        catch (Exception ex)
        {
            return OcrResult.Failure($"Error durante la ejecución de OCR: {ex.Message}", EngineName);
        }
    }

    /// <inheritdoc />
    public virtual async Task<OcrResult> RecognizeFromStreamAsync(
        Stream imageStream,
        bool preprocess = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(imageStream);
            cancellationToken.ThrowIfCancellationRequested();

            using var memoryStream = new MemoryStream();
            await imageStream.CopyToAsync(memoryStream, cancellationToken).ConfigureAwait(false);
            return await RecognizeFromBytesAsync(memoryStream.ToArray(), preprocess, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OcrResult.Failure("El reconocimiento OCR fue cancelado.", EngineName);
        }
        catch (Exception ex)
        {
            return OcrResult.Failure($"Error al procesar el flujo de imagen para OCR: {ex.Message}", EngineName);
        }
    }

    /// <summary>
    /// Ordena las líneas detectadas de arriba hacia abajo y de izquierda a derecha,
    /// uniendo fragmentos que pertenecen a la misma fila tabular (ej. descripción + importe o serie + correlativo)
    /// pero manteniendo separadas las columnas independientes (ej. razón social a la izquierda y recuadro RUC SUNAT a la derecha).
    /// </summary>
    protected static IReadOnlyList<OcrLine> MergeAndOrderOcrLines(List<OcrLine> lines)
    {
        if (lines.Count <= 1)
        {
            return lines;
        }

        var sortedByY = lines.OrderBy(l => l.BoundingBox.Y + (l.BoundingBox.Height * 0.5f)).ThenBy(l => l.BoundingBox.X).ToList();
        var result = new List<OcrLine>();

        var i = 0;
        while (i < sortedByY.Count)
        {
            var current = sortedByY[i];
            var rowGroup = new List<OcrLine> { current };
            var currentCenterY = current.BoundingBox.Y + (current.BoundingBox.Height * 0.5f);

            var j = i + 1;
            while (j < sortedByY.Count)
            {
                var candidate = sortedByY[j];
                var candidateCenterY = candidate.BoundingBox.Y + (candidate.BoundingBox.Height * 0.5f);
                var refHeight = Math.Max(current.BoundingBox.Height, candidate.BoundingBox.Height);
                var verticalTolerance = Math.Max(6f, refHeight * 0.55f);

                if (Math.Abs(candidateCenterY - currentCenterY) <= verticalTolerance)
                {
                    rowGroup.Add(candidate);
                    j++;
                }
                else
                {
                    break;
                }
            }

            if (rowGroup.Count == 1)
            {
                result.Add(current);
            }
            else
            {
                var orderedRow = rowGroup.OrderBy(r => r.BoundingBox.X).ToList();
                var currentSegment = new List<OcrLine> { orderedRow[0] };

                for (var k = 1; k < orderedRow.Count; k++)
                {
                    var prev = currentSegment[^1];
                    var next = orderedRow[k];
                    var horizontalGap = next.BoundingBox.X - prev.BoundingBox.Right;
                    var maxCloseGap = Math.Max(prev.BoundingBox.Height * 2.5f, 38f);

                    var combinedLeftText = string.Join(" ", currentSegment.Select(s => s.Text));
                    if (ShouldMergeHorizontalSegments(combinedLeftText, next.Text, horizontalGap, maxCloseGap))
                    {
                        currentSegment.Add(next);
                    }
                    else
                    {
                        result.Add(BuildMergedLine(currentSegment));
                        currentSegment = [next];
                    }
                }

                if (currentSegment.Count > 0)
                {
                    result.Add(BuildMergedLine(currentSegment));
                }
            }

            i = j;
        }

        return result;
    }

    private static bool ShouldMergeHorizontalSegments(
        string leftText,
        string rightText,
        float horizontalGap,
        float maxCloseGap)
    {
        var rightTrimmed = rightText.Trim();
        if (string.IsNullOrEmpty(rightTrimmed))
        {
            return true;
        }

        // Nunca fusionar una columna izquierda con el recuadro derecho SUNAT (RUC, BOLETA, FACTURA, NOTA DE CREDITO, DIA/MES/AÑO)
        if (StartsWithSunatBoxHeader(rightTrimmed))
        {
            return false;
        }

        // Si están cerca horizontalmente (misma frase o etiqueta + valor inmediato), unir
        if (horizontalGap <= maxCloseGap)
        {
            return true;
        }

        // Si están separados por el ancho del comprobante, solo unir si es una fila tabular (ej. ítem + precio o SUBTOTAL/IGV/TOTAL + monto)
        return LooksLikeTableRowContinuation(leftText, rightTrimmed);
    }

    private static bool StartsWithSunatBoxHeader(string text) =>
        text.StartsWith("R.U.C", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("RUC", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("BOLET", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("B0LET", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("FACTUR", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("NOTA DE", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("DIA ", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("DÍA ", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("MES ", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeTableRowContinuation(string leftText, string rightTrimmed)
    {
        // Si la izquierda es una etiqueta de resumen tributario/financiero y la derecha contiene moneda o importe,
        // unir exclusivamente en esa fila de resumen (sin mezclar ítems de productos).
        if (LooksLikeSummaryLabelText(leftText))
        {
            return StartsWithCurrencyOrNoisyCurrency(rightTrimmed) || char.IsDigit(rightTrimmed[0]);
        }

        // En filas de la tabla de productos: unir únicamente si la columna derecha inicia con moneda explícita
        // o tiene formato decimal / centavos separados por espacio (ej. "4.50", "5 70", "19 90", "6.00.").
        // Nunca interpretar automáticamente enteros puros sin separador decimal (ej. "1990", "600") ni concentraciones/códigos.
        if (StartsWithCurrencyOrNoisyCurrency(rightTrimmed) ||
            LooksLikeExplicitDecimalOrSpacedCents(rightTrimmed))
        {
            // Evitar fusionar una serie "001- N° 0000418" del recuadro derecho con una línea de dirección/teléfono de la izquierda
            if (rightTrimmed.StartsWith("00", StringComparison.Ordinal) &&
                (rightTrimmed.Contains('-') || rightTrimmed.Contains("N°", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return true;
        }

        // Si el segmento derecho es una fracción/cantidad ("F10") y la izquierda no es encabezado de empresa/dirección
        if ((rightTrimmed.StartsWith('F') || rightTrimmed.StartsWith('f')) &&
            rightTrimmed.Length <= 4 &&
            rightTrimmed.Any(char.IsDigit))
        {
            return true;
        }

        // Si la izquierda es una serie ("001 -") y la derecha es el correlativo ("N° 0000418")
        if (rightTrimmed.StartsWith("N°", StringComparison.OrdinalIgnoreCase) ||
            rightTrimmed.StartsWith("Nº", StringComparison.OrdinalIgnoreCase) ||
            rightTrimmed.StartsWith("NRO", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool LooksLikeExplicitDecimalOrSpacedCents(string text)
    {
        var cleaned = text.Trim().TrimEnd('.', ',', ';', '}', ']', ')');
        if (cleaned.Length < 3 || !char.IsAsciiDigit(cleaned[0]))
        {
            return false;
        }

        // Formato decimal explícito: dígitos + '.'/',' + 2 dígitos finales (ej. "4.50", "15.00", "0.25")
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

        // Centavos separados por espacio: 1-4 dígitos + espacio + 2 dígitos exactos (ej. "5 70", "19 90")
        var parts = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 &&
            parts[0].Length is >= 1 and <= 4 && parts[0].All(char.IsAsciiDigit) &&
            parts[1].Length == 2 && parts[1].All(char.IsAsciiDigit))
        {
            return true;
        }

        return false;
    }

    private static bool StartsWithCurrencyOrNoisyCurrency(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.StartsWith("S/", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("S1.", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("5/.", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("US$", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith('$') ||
            text.StartsWith("PEN ", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("USD ", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Variantes OCR frecuentes de "S/" en tickets térmicos: "S;", "s;", "S:", "s,", "S'"
        if (text.Length >= 2 &&
            (text[0] == 'S' || text[0] == 's') &&
            (text[1] == ';' || text[1] == ':' || text[1] == ',' || text[1] == '\'') &&
            (text.Length == 2 || char.IsWhiteSpace(text[2]) || char.IsDigit(text[2])))
        {
            return true;
        }

        return false;
    }

    private static bool LooksLikeSummaryLabelText(string leftText) =>
        leftText.Contains("TOTAL", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("T0TAL", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("SUBTOTAL", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("SUB TOTAL", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("SUB-TOTAL", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("VALOR", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("BASE IMP", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("OP.", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("OP ", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("OP-", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("GRAVAD", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("GLAVAD", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("EXONERAD", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("INAFECT", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("I.G.V", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("IGV", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("IMPUESTO", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("ICBPER", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("REDONDEO", StringComparison.OrdinalIgnoreCase) ||
        leftText.Contains("DESCUENTO", StringComparison.OrdinalIgnoreCase);

    private static OcrLine BuildMergedLine(List<OcrLine> segment)
    {
        if (segment.Count == 1)
        {
            return segment[0];
        }

        var minX = segment.Min(l => l.BoundingBox.X);
        var minY = segment.Min(l => l.BoundingBox.Y);
        var maxRight = segment.Max(l => l.BoundingBox.Right);
        var maxBottom = segment.Max(l => l.BoundingBox.Bottom);

        return new OcrLine
        {
            Text = string.Join("   ", segment.Select(s => s.Text)),
            Confidence = segment.Average(s => s.Confidence),
            BoundingBox = new OcrBoundingBox(minX, minY, maxRight - minX, maxBottom - minY),
            Words = segment.SelectMany(s => s.Words).ToList()
        };
    }

#if !ANDROID && !WINDOWS && !IOS && !MACCATALYST
    /// <summary>
    /// Devuelve el nombre del motor en el target net10.0 puro (pruebas unitarias).
    /// </summary>
    protected virtual string GetPlatformEngineName() => "Simulated/In-Memory OCR (net10.0)";

    /// <summary>
    /// Respaldo para el target net10.0 puro.
    /// </summary>
    protected virtual Task<OcrResult> RecognizePlatformBytesAsync(
        byte[] imageBytes,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(OcrResult.Failure(
            "El motor OCR nativo requiere ejecutarse sobre Android, Windows, iOS o MacCatalyst.",
            EngineName));
    }
#endif
}
