using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using RendiGastos.Scanit.Configuracion;
using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;
using RendiGastos.Scanit.Perfiles;

namespace RendiGastos.Scanit.Servicios;

/// <summary>
/// Implementación completa de <see cref="IReceiptParser"/> con reglas heurísticas, expresiones regulares,
/// tolerancia a ruido OCR y validación cruzada matemática para extraer todos los datos clave de boletas,
/// facturas, notas de crédito y tickets.
/// </summary>
public partial class ReceiptParserService : IReceiptParser
{
    private readonly OcrScannerOptions _options;
    private readonly Dictionary<string, ICountryReceiptProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);

    private const decimal MaxAuthorizedAmount = 999999999.99m;

    private static readonly string[] IgnoredHeaderKeywords =
    [
        "BOLETA", "B0LETA", "FACTURA", "NOTA DE CREDITO", "NOTA DE CRÉDITO", "RECIBO POR HONORARIOS", "RECIBO DE HONORARIOS",
        "TICKET", "COMPROBANTE", "ELECTRONICA", "ELECTRÓNICA", "ELECTRONICO", "ELECTRÓNICO", "RUC", "R.U.C.",
        "AV.", "AVENIDA", "JR.", "JIRON", "JIRÓN", "CALLE", "CA.", "PSJ.", "PASAJE",
        "MZ.", "LOTE", "LT.", "URB.", "URBANIZACION", "DISTRITO", "PROVINCIA", "DEPARTAMENTO",
        "LIMA", "AREQUIPA", "TRUJILLO", "CUSCO", "CALLAO",
        "TELF", "TELEFONO", "TELÉFONO", "CEL", "WWW.", "HTTP", "EMAIL", "CORREO", "E-MAIL",
        "SUCURSAL", "TIENDA", "LOCAL", "CAJA", "CAJERO", "ATENDIDO", "FECHA", "HORA",
        "SEÑOR", "SENOR", "CLIENTE", "DIRECCION", "DIRECCIÓN", "CANT", "DESCRIPCION"
    ];

    private static readonly string[] PrinterFooterNoiseKeywords =
    [
        "IMPRESIONES", "IMPRENTA", "GRAFIC", "GRÁFIC", "AUTORIZADO", "N° AUT", "Nº AUT", "N'AUT", "F.I.", "DEL 0"
    ];

    private static readonly string[] NonItemLineKeywords =
    [
        "SUBTOTAL", "SUB TOTAL", "SUB-TOTAL", "OP. GRAVADA", "OP. GRAVADAS", "OP GRAVADA", "OP. GRAVACLA", "OPERACION GRAVADA",
        "OP. EXONERADA", "OP- EXONERADA", "OP. INAFECTA", "GRAVADA", "GRAVACLA", "EXONERADA", "INAFECTA", "DESCUENTO",
        "RETENCION", "RETENCIÓN", "PERCEPCION", "PERCEPCIÓN", "DETRACCION", "DETRACCIÓN", "OTROS TRIBUTOS", "OTROS CARGOS",
        "I.G.V", "IGV", "ICBPER", "IMPORTE TOTAL", "TOTAL A PAGAR", "TOTAL VENTA", "TOTAL S/", "TOTAL SI.",
        "TOTAL NETO", "TOTAL HONORARIOS", "TOTAL POR HONORARIOS", "NETO RECIBIDO", "NETO A RECIBIR",
        "PRECIO VENTA", "VALOR VENTA", "MONTO NETO", "SON:", "EFECTIVO", "VUELTO", "CAMBIO",
        "TARJETA", "VISA", "MASTERCARD", "AMEX", "YAPE", "PLIN", "TRANSFERENCIA", "FORMA DE PAGO", "PAGOS REALIZADOS",
        "TIPO DE PAGO", "DEBITO", "DÉBITO", "DÉBI", "DEBIÍO", "CANCELADO", "CONDICION DE PAGO", "CONTADO", "CREDITO", "CRÉDITO", "REPRESENTACION IMPRESA", "REPRESENTACIÓN IMPRESA",
        "AUTORIZADO MEDIANTE", "RESOLUCION", "SUNAT", "GRACIAS POR SU COMPRA", "VUELVA PRONTO",
        "CONSULTE SU COMPROBANTE", "HASH:", "RESUMEN:", "CANT.", "CANTIDAD", "CANT PRECIO", "DESCRIPCION", "DESCRIPCIÓN",
        "P.UNIT", "P. UNIT", "PRECIO UNIT", "IMPORTE", "CLIENTE", "SEÑOR", "SENOR", "DIRECCION", "FECHA", "RUC", "R.U.C",
        "TELF", "CEL.", "JR.", "AV.", "IMPRESIONES", "SERIE:", "CAJERO", "VENDEDOR", "TURNO", "BILLETERA"
    ];

    private static readonly Dictionary<string, int> SpanishMonths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ENERO"] = 1, ["ENE"] = 1,
        ["FEBRERO"] = 2, ["FEB"] = 2,
        ["MARZO"] = 3, ["MAR"] = 3,
        ["ABRIL"] = 4, ["ABR"] = 4,
        ["MAYO"] = 5, ["MAY"] = 5,
        ["JUNIO"] = 6, ["JUN"] = 6,
        ["JULIO"] = 7, ["JUL"] = 7,
        ["AGOSTO"] = 8, ["AGO"] = 8,
        ["SETIEMBRE"] = 9, ["SEPTIEMBRE"] = 9, ["SET"] = 9, ["SEP"] = 9,
        ["OCTUBRE"] = 10, ["OCT"] = 10,
        ["NOVIEMBRE"] = 11, ["NOV"] = 11,
        ["DICIEMBRE"] = 12, ["DIC"] = 12
    };

    /// <summary>
    /// Inicializa una nueva instancia de <see cref="ReceiptParserService"/> con los perfiles configurados.
    /// </summary>
    /// <param name="options">Opciones de configuración de <c>ocr</c>.</param>
    /// <param name="profiles">Perfiles de país inyectados en el contenedor DI.</param>
    public ReceiptParserService(
        OcrScannerOptions options,
        IEnumerable<ICountryReceiptProfile>? profiles = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));

        RegisterProfile(new PeruProfile());

        if (profiles is not null)
        {
            foreach (var profile in profiles)
            {
                RegisterProfile(profile);
            }
        }

        foreach (var customProfile in _options.CustomProfiles)
        {
            RegisterProfile(customProfile);
        }
    }

    /// <inheritdoc />
    public ICountryReceiptProfile DefaultProfile =>
        _profiles.TryGetValue(_options.DefaultCountryCode, out var profile)
            ? profile
            : _profiles["PE"];

    /// <inheritdoc />
    public IReadOnlyDictionary<string, ICountryReceiptProfile> RegisteredProfiles => _profiles;

    /// <inheritdoc />
    public void RegisterProfile(ICountryReceiptProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _profiles[profile.CountryCode] = profile;
    }

    /// <inheritdoc />
    public virtual async Task<ReceiptData> ParseAsync(
        OcrResult ocrResult,
        string? countryCode = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ocrResult);

        var profile = ResolveProfile(countryCode);
        var receipt = await ParseTextAsync(ocrResult.Text, countryCode, cancellationToken).ConfigureAwait(false);
        receipt.SpatialOcrText = BuildSpatialTextFromOcrResult(ocrResult, receipt.RawOcrText);

        // Recuperación geométrica 2D controlada por BoundingBox cuando columnas separadas quedaron en líneas distintas
        // (sin inventar importes ni sobrescribir valores ya reconocidos).
        if (ocrResult.Lines.Count > 0 &&
            (!receipt.Subtotal.HasValue ||
             (!receipt.TaxAmount.HasValue && receipt.DocumentType != ReceiptDocumentType.ReciboPorHonorarios) ||
             !receipt.Total.HasValue))
        {
            if (TryRecoverMissingAmountsFromSpatialLines(ocrResult.Lines, profile, receipt))
            {
                ValidateFinancialCoherenceWithoutMutation(ocrResult.Text, profile, receipt, hasCandidateConflict: false);
                EvaluateDoubtfulFields(receipt, profile);
            }
        }

        // Refinamiento espacial 2D de la tabla de productos usando BoundingBox para separar ítems multilínea
        // sin colapsar toda la tabla en un único ítem ni inventar precios.
        if (ocrResult.Lines.Count > 0)
        {
            var spatialItems = TryExtractTableZoneItemsWithBounds(ocrResult.Lines, receipt.Total);
            if (spatialItems.Count > 0 && ShouldAdoptSpatialItems(spatialItems, receipt.Items))
            {
                receipt.Items = spatialItems;
                var avgItemConf = receipt.Items.Average(it => it.Confidence);
                if (receipt.Total is > 0 && Math.Abs(receipt.Items.Sum(it => it.TotalPrice) - receipt.Total.Value) <= 0.25m)
                {
                    avgItemConf = Math.Min(0.95, avgItemConf + 0.03);
                }

                receipt.FieldConfidences[ReceiptFieldNames.Items] = Math.Round(avgItemConf, 2);
            }
        }

        if (ocrResult.Confidence > 0 && ocrResult.Confidence < 0.75)
        {
            var factor = Math.Clamp(ocrResult.Confidence + 0.15, 0.65, 1.0);
            foreach (var key in receipt.FieldConfidences.Keys.ToList())
            {
                receipt.FieldConfidences[key] = Math.Round(receipt.FieldConfidences[key] * factor, 2);
            }

            EvaluateDoubtfulFields(receipt, profile);
        }

        return receipt;
    }

    /// <inheritdoc />
    public virtual Task<ReceiptData> ParseTextAsync(
        string rawOcrText,
        string? countryCode = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var profile = ResolveProfile(countryCode);
        var fullText = rawOcrText ?? string.Empty;

        var allLines = fullText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        // Separar líneas de contenido OCR de posibles cargas QR (pipe-delimited o URLs)
        // para evaluar de forma independiente la evidencia OCR y la evidencia QR antes de fusionarlas.
        var lines = allLines.Where(l => !IsQrOrUrlPayloadLine(l)).ToList();
        var ocrText = string.Join(Environment.NewLine, lines);

        var receipt = new ReceiptData
        {
            RawOcrText = fullText,
            SpatialOcrText = BuildSpatialTextFromRawText(fullText),
            CountryCode = profile.CountryCode,
            Currency = string.Empty,
            CurrencySymbol = string.Empty,
            TaxRate = profile.DefaultTaxRate
        };

        // 1. Tipo de documento (Boleta, Factura, Recibo por Honorarios, Nota de crédito, Ticket)
        receipt.DocumentType = profile.DetectDocumentType(ocrText, lines, out var docTypeConfidence);
        receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = docTypeConfidence;

        // 2. RUC / RUT del emisor
        receipt.EmitterTaxId = profile.ExtractEmitterTaxId(ocrText, lines, out var taxIdConfidence);
        receipt.FieldConfidences[ReceiptFieldNames.EmitterTaxId] = taxIdConfidence;
        if (!string.IsNullOrWhiteSpace(receipt.EmitterTaxId) && !profile.ValidateTaxId(receipt.EmitterTaxId, out _))
        {
            receipt.ValidationWarnings.Add($"El {profile.TaxIdLabel} '{receipt.EmitterTaxId}' no superó la validación de dígito verificador.");
        }

        // 3. Serie y número correlativo
        receipt.SeriesAndNumber = profile.ExtractSeriesAndNumber(
            ocrText,
            lines,
            receipt.DocumentType,
            out var series,
            out var correlative,
            out var seriesConfidence);
        receipt.Series = series;
        receipt.CorrelativeNumber = correlative;
        receipt.FieldConfidences[ReceiptFieldNames.SeriesAndNumber] = seriesConfidence;

        // Refinamiento prudente por prefijo inequívoco de serie (excluyendo E001/E### por ambigüedad SEE-SOL)
        if (receipt.DocumentType == ReceiptDocumentType.Unknown && !string.IsNullOrWhiteSpace(series))
        {
            if (series.StartsWith("FC", StringComparison.OrdinalIgnoreCase) || series.StartsWith("BC", StringComparison.OrdinalIgnoreCase))
            {
                receipt.DocumentType = ReceiptDocumentType.NotaDeCredito;
                receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.84;
            }
            else if (series.StartsWith('F') || series.StartsWith('f'))
            {
                receipt.DocumentType = ReceiptDocumentType.Factura;
                receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.86;
            }
            else if (series.StartsWith('B') || series.StartsWith('b') || series.Equals("EB01", StringComparison.OrdinalIgnoreCase))
            {
                receipt.DocumentType = ReceiptDocumentType.Boleta;
                receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.84;
            }
            else if (series.StartsWith('T') || series.StartsWith('t'))
            {
                receipt.DocumentType = ReceiptDocumentType.Ticket;
                receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.82;
            }
        }

        if (receipt.DocumentType == ReceiptDocumentType.ReciboPorHonorarios)
        {
            receipt.TaxRate = 0m;
        }

        // 4. Razón social / Nombre comercial del emisor
        receipt.EmitterName = ExtractEmitterName(lines, receipt.EmitterTaxId, out var emitterNameConfidence);
        receipt.FieldConfidences[ReceiptFieldNames.EmitterName] = emitterNameConfidence;

        // 5. Fecha de emisión (dd/MM/yyyy, dd-MM-yyyy, yyyy-MM-dd, o recuadro DIA/MES/AÑO)
        receipt.IssueDate = ExtractIssueDate(ocrText, lines, out var dateConfidence);
        receipt.FieldConfidences[ReceiptFieldNames.IssueDate] = dateConfidence;

        // 6. Moneda explícita (PEN, S/, USD, $, u otras monedas detectadas sin inventar PEN si falta evidencia)
        var (currencyCode, currencySymbol, currencyConfidence) = ExtractCurrency(ocrText, profile);
        receipt.Currency = currencyCode;
        receipt.CurrencySymbol = currencySymbol;
        receipt.FieldConfidences[ReceiptFieldNames.Currency] = currencyConfidence;
        if (!string.IsNullOrWhiteSpace(currencyCode) &&
            !string.Equals(currencyCode, "PEN", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(currencyCode, "USD", StringComparison.OrdinalIgnoreCase))
        {
            receipt.ValidationWarnings.Add($"Se detectó una moneda no soportada para nuevos gastos ({currencyCode}); requiere revisión.");
        }

        // 7. Ítems del comprobante (primera pasada directa)
        receipt.Items = ExtractItems(lines, null, out var itemsConfidence);

        // 8. Montos: extracción estricta exclusivamente de importes explícitamente reconocidos (sin fabricación de IGV ni subtotal)
        ExtractAmounts(ocrText, lines, profile, receipt);

        // Segunda pasada de ítems con el Total ya conocido (solo para mejorar extracción de ítems, nunca para fabricar impuestos)
        if (receipt.Items.Count == 0 || receipt.Items.Any(it => it.TotalPrice <= 0))
        {
            var secondPassItems = ExtractItems(lines, receipt.Total, out var secondPassConfidence);
            if (secondPassItems.Count > 0)
            {
                receipt.Items = secondPassItems;
                itemsConfidence = secondPassConfidence;

                if ((!receipt.Total.HasValue || receipt.Total.Value <= 0) &&
                    !receipt.Subtotal.HasValue &&
                    !receipt.TaxAmount.HasValue &&
                    receipt.Items.Sum(it => it.TotalPrice) > 0)
                {
                    ExtractAmounts(ocrText, lines, profile, receipt);
                }
            }
        }

        // Re-evaluar confianza de ítems con el Total ya determinado
        if (receipt.Items.Count > 0)
        {
            var avgItemConf = receipt.Items.Average(it => it.Confidence);
            if (receipt.Total is > 0)
            {
                var sumItems = receipt.Items.Sum(it => it.TotalPrice);
                if (Math.Abs(sumItems - receipt.Total.Value) <= 0.25m)
                {
                    avgItemConf = Math.Min(0.95, avgItemConf + 0.03);
                }
            }

            itemsConfidence = Math.Round(avgItemConf, 2);
        }

        receipt.FieldConfidences[ReceiptFieldNames.Items] = itemsConfidence;

        // 9. Fusión determinista con código QR SUNAT validado (formato pipe-delimited oficial)
        TryApplySunatQrPipeSummary(fullText, profile, receipt);

        if (receipt.DocumentType == ReceiptDocumentType.ReciboPorHonorarios)
        {
            receipt.TaxRate = 0m;
        }

        // 10. Evaluación de campos dudosos y confianza global honesta
        EvaluateDoubtfulFields(receipt, profile);

        return Task.FromResult(receipt);
    }

    private ICountryReceiptProfile ResolveProfile(string? countryCode)
    {
        if (!string.IsNullOrWhiteSpace(countryCode) && _profiles.TryGetValue(countryCode.Trim(), out var found))
        {
            return found;
        }

        return DefaultProfile;
    }

    private static string? ExtractEmitterName(IReadOnlyList<string> lines, string? emitterTaxId, out double confidence)
    {
        confidence = 0.0;
        if (lines.Count == 0)
        {
            return null;
        }

        var headerLimit = Math.Min(lines.Count, 12);

        // 1. Buscar etiqueta explícita "RAZON SOCIAL:" o "EMISOR:" en el encabezado
        for (var i = 0; i < headerLimit; i++)
        {
            var line = StripRightSunatBoxFromLine(lines[i]);
            if (IsCustomerOrBodyStartLine(line))
            {
                break;
            }

            if (IsPrinterFooterLine(line))
            {
                continue;
            }

            var match = ExplicitIssuerLabelRegex().Match(line);
            if (match.Success)
            {
                var candidate = CleanCompanyName(match.Groups[1].Value);
                if (candidate.Length >= 3)
                {
                    confidence = 0.95;
                    return candidate;
                }
            }
        }

        // 2. Buscar línea con sufijo societario (S.A.C., S.A., S.R.L., E.I.R.L., S.A.A.) en el encabezado (excluyendo pie de imprenta)
        for (var i = 0; i < headerLimit; i++)
        {
            var rawLine = lines[i];
            if (IsCustomerOrBodyStartLine(rawLine))
            {
                break;
            }

            if (IsPrinterFooterLine(rawLine))
            {
                continue;
            }

            var line = StripRightSunatBoxFromLine(rawLine);
            if (CorporateSuffixRegex().IsMatch(line) && !line.Contains("CLIENTE", StringComparison.OrdinalIgnoreCase))
            {
                var candidate = CleanCompanyName(line);
                if (candidate.Length >= 3)
                {
                    confidence = 0.95;
                    return candidate;
                }
            }
        }

        // 3. Buscar nombre comercial y/o titular ("De: <Nombre>") en las primeras líneas del encabezado
        string? commercialBrand = null;
        string? ownerDeName = null;

        for (var i = 0; i < Math.Min(lines.Count, 8); i++)
        {
            var rawLine = lines[i];
            if (IsCustomerOrBodyStartLine(rawLine))
            {
                break;
            }

            if (IsPrinterFooterLine(rawLine))
            {
                continue;
            }

            var line = StripRightSunatBoxFromLine(rawLine).Trim();
            if (line.Length < 3)
            {
                continue;
            }

            // Detectar línea "De: César Augusto Cornejo Morales" típica de RUC 10 (Persona Natural con Negocio)
            var deMatch = OwnerDeLineRegex().Match(line);
            if (deMatch.Success)
            {
                var cleanedOwner = CleanCompanyName(deMatch.Groups[1].Value);
                if (cleanedOwner.Length >= 4)
                {
                    ownerDeName = cleanedOwner;
                }

                continue;
            }

            if (!string.IsNullOrWhiteSpace(emitterTaxId) && line.Contains(emitterTaxId, StringComparison.Ordinal))
            {
                continue;
            }

            if (IsHeaderNoiseLine(line))
            {
                continue;
            }

            if (commercialBrand is null)
            {
                var candidate = CleanCompanyName(line);
                if (candidate.Length >= 3 && candidate.Any(char.IsLetter))
                {
                    commercialBrand = candidate;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(commercialBrand) && !string.IsNullOrWhiteSpace(ownerDeName))
        {
            confidence = 0.92;
            return $"{commercialBrand} ({ownerDeName})";
        }

        if (!string.IsNullOrWhiteSpace(commercialBrand))
        {
            confidence = 0.85;
            return commercialBrand;
        }

        if (!string.IsNullOrWhiteSpace(ownerDeName))
        {
            confidence = 0.88;
            return ownerDeName;
        }

        return null;
    }

    private static DateTime? ExtractIssueDate(string fullText, IReadOnlyList<string> lines, out double confidence)
    {
        confidence = 0.0;

        // 1. Buscar primero en líneas con etiqueta de fecha ("FECHA DE EMISION", "FECHA:", "EMISION:"), excluyendo pie de imprenta ("F.I.")
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (IsPrinterFooterLine(line))
            {
                continue;
            }

            if (DateLabelRegex().IsMatch(line))
            {
                var parsed = TryParseDateFromText(line, out var score);
                if (parsed.HasValue)
                {
                    confidence = Math.Min(0.98, score + 0.06);
                    return parsed.Value;
                }

                // A veces la fecha está en la línea inmediatamente siguiente a "FECHA DE EMISION:"
                if (i + 1 < lines.Count && !IsPrinterFooterLine(lines[i + 1]))
                {
                    var nextParsed = TryParseDateFromText(lines[i + 1], out var nextScore);
                    if (nextParsed.HasValue)
                    {
                        confidence = Math.Min(0.95, nextScore + 0.04);
                        return nextParsed.Value;
                    }
                }
            }
        }

        // 2. Buscar recuadro tabular peruano "DIA | MES | AÑO" seguido de números en la misma línea o siguientes
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (DayMonthYearBoxHeaderRegex().IsMatch(line))
            {
                for (var offset = 0; offset <= 2 && i + offset < lines.Count; offset++)
                {
                    var boxMatch = SpacedDayMonthYearNumbersRegex().Match(lines[i + offset]);
                    if (boxMatch.Success &&
                        int.TryParse(boxMatch.Groups[1].Value, out var bDay) &&
                        int.TryParse(boxMatch.Groups[2].Value, out var bMonth) &&
                        int.TryParse(boxMatch.Groups[3].Value, out var bYear))
                    {
                        if (bYear < 100)
                        {
                            bYear += 2000;
                        }

                        if (TryBuildValidDate(bYear, bMonth, bDay, out var boxDate, out confidence))
                        {
                            return boxDate;
                        }
                    }
                }
            }
        }

        // 3. Buscar en las líneas que NO sean pie de imprenta cualquier patrón de fecha válido
        foreach (var line in lines)
        {
            if (IsPrinterFooterLine(line))
            {
                continue;
            }

            var fallbackDate = TryParseDateFromText(line, out var fallbackScore);
            if (fallbackDate.HasValue)
            {
                confidence = fallbackScore;
                return fallbackDate.Value;
            }
        }

        return null;
    }

    private static DateTime? TryParseDateFromText(string text, out double confidence)
    {
        confidence = 0.0;

        // Formato ISO: yyyy-MM-dd o yyyy/MM/dd
        var isoMatch = IsoDateRegex().Match(text);
        if (isoMatch.Success &&
            int.TryParse(isoMatch.Groups[1].Value, out var isoYear) &&
            int.TryParse(isoMatch.Groups[2].Value, out var isoMonth) &&
            int.TryParse(isoMatch.Groups[3].Value, out var isoDay) &&
            TryBuildValidDate(isoYear, isoMonth, isoDay, out var isoDate, out confidence))
        {
            return isoDate;
        }

        // Formato latino: dd/MM/yyyy, dd-MM-yyyy, dd.MM.yyyy (o año de 2 dígitos dd/MM/yy)
        foreach (Match dmyMatch in DmyDateRegex().Matches(text))
        {
            if (!int.TryParse(dmyMatch.Groups[1].Value, out var day) ||
                !int.TryParse(dmyMatch.Groups[2].Value, out var month) ||
                !int.TryParse(dmyMatch.Groups[3].Value, out var year))
            {
                continue;
            }

            if (year < 100)
            {
                year += 2000;
            }

            if (TryBuildValidDate(year, month, day, out var dmyDate, out confidence))
            {
                return dmyDate;
            }
        }

        // Formato textual: "15 DE MARZO DEL 2026" o "15 MAR 2026"
        var textDateMatch = TextualSpanishDateRegex().Match(text);
        if (textDateMatch.Success &&
            int.TryParse(textDateMatch.Groups[1].Value, out var tDay) &&
            SpanishMonths.TryGetValue(textDateMatch.Groups[2].Value.ToUpperInvariant(), out var tMonth) &&
            int.TryParse(textDateMatch.Groups[3].Value, out var tYear))
        {
            if (tYear < 100)
            {
                tYear += 2000;
            }

            if (TryBuildValidDate(tYear, tMonth, tDay, out var textualDate, out confidence))
            {
                return textualDate;
            }
        }

        return null;
    }

    private static bool TryBuildValidDate(int year, int month, int day, out DateTime date, out double confidence)
    {
        date = default;
        confidence = 0.0;

        if (year < 2000 || year > DateTime.Now.Year + 2 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        date = new DateTime(year, month, day);
        confidence = date <= DateTime.Today.AddDays(2) ? 0.92 : 0.65;
        return true;
    }

    private static (string CurrencyCode, string CurrencySymbol, double Confidence) ExtractCurrency(
        string fullText,
        ICountryReceiptProfile profile)
    {
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return (string.Empty, string.Empty, 0.0);
        }

        // Priorizar evidencia de moneda en líneas de totales/resumen tributario o importe en letras
        // para evitar que una referencia informativa al pie (ej. tipo de cambio USD o soles) sobrescriba la moneda real.
        var lines = fullText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int summaryPenHits = 0;
        int summaryUsdHits = 0;
        bool totalLineHasPen = false;
        bool totalLineHasUsd = false;

        foreach (var line in lines)
        {
            bool isTotalLine = TotalLineRegex().IsMatch(line) || SonSpanishWordsRegex().IsMatch(line);
            bool isSummaryLine = isTotalLine || SubtotalLineRegex().IsMatch(line) || TaxLineRegex().IsMatch(line);
            if (!isSummaryLine)
            {
                continue;
            }

            bool hasPen = PenCurrencyRegex().IsMatch(line);
            bool hasUsd = UsdCurrencyRegex().IsMatch(line) || (!hasPen && line.Contains('$'));

            if (hasPen)
            {
                summaryPenHits++;
                if (isTotalLine) totalLineHasPen = true;
            }

            if (hasUsd)
            {
                summaryUsdHits++;
                if (isTotalLine) totalLineHasUsd = true;
            }
        }

        if (summaryPenHits > 0 && summaryUsdHits == 0)
        {
            return ("PEN", "S/", 0.95);
        }

        if (summaryUsdHits > 0 && summaryPenHits == 0)
        {
            return ("USD", "US$", 0.95);
        }

        if (summaryPenHits > 0 && summaryUsdHits > 0)
        {
            if (totalLineHasPen && !totalLineHasUsd)
            {
                return ("PEN", "S/", 0.90);
            }

            if (totalLineHasUsd && !totalLineHasPen)
            {
                return ("USD", "US$", 0.90);
            }

            // Conflicto real de monedas en líneas de totales: marcar confianza baja para revisión explícita.
            return (summaryPenHits >= summaryUsdHits ? "PEN" : "USD",
                    summaryPenHits >= summaryUsdHits ? "S/" : "US$",
                    0.50);
        }

        bool docHasPen = PenCurrencyRegex().IsMatch(fullText);
        bool docHasUsd = UsdCurrencyRegex().IsMatch(fullText);

        if (docHasPen && !docHasUsd)
        {
            return ("PEN", "S/", 0.95);
        }

        if (docHasUsd && !docHasPen)
        {
            return ("USD", "US$", 0.95);
        }

        if (docHasPen && docHasUsd)
        {
            // Evitar que menciones de "TIPO DE CAMBIO USD" en comprobantes en Soles desplace a PEN.
            int penCount = PenCurrencyRegex().Matches(fullText).Count;
            int usdCount = UsdCurrencyRegex().Matches(fullText).Count;
            if (penCount > usdCount)
            {
                return ("PEN", "S/", 0.85);
            }

            if (usdCount > penCount)
            {
                return ("USD", "US$", 0.85);
            }

            return ("PEN", "S/", 0.55);
        }

        var foreignMatch = UnsupportedCurrencyRegex().Match(fullText);
        if (foreignMatch.Success)
        {
            var token = foreignMatch.Value.Trim().ToUpperInvariant();
            return token switch
            {
                "€" or "EUR" or "EURO" or "EUROS" => ("EUR", "€", 0.90),
                "£" or "GBP" => ("GBP", "£", 0.90),
                "CLP" => ("CLP", "CLP", 0.88),
                "BRL" or "R$" => ("BRL", "R$", 0.88),
                "MXN" => ("MXN", "MXN", 0.88),
                "COP" => ("COP", "COP", 0.88),
                "ARS" => ("ARS", "ARS", 0.88),
                "BOB" => ("BOB", "Bs", 0.88),
                _ => (token, token, 0.85)
            };
        }

        if (fullText.Contains('$'))
        {
            return ("USD", "$", 0.78);
        }

        // Si no existe ninguna evidencia de moneda en el texto OCR, no inventarla silenciosamente.
        return (string.Empty, string.Empty, 0.0);
    }

    private readonly record struct AmountCandidate(
        decimal Value,
        int Priority,
        double Confidence,
        bool HasExplicitDecimals = true,
        bool WasRateSkipped = false,
        string? RawToken = null);

    private enum VerticalSummarySlotKind
    {
        None = 0,
        Subtotal = 1,
        Tax = 2,
        Total = 3,
        OtherSummary = 4
    }

    private static void ExtractAmounts(
        string fullText,
        IReadOnlyList<string> lines,
        ICountryReceiptProfile profile,
        ReceiptData receipt)
    {
        var subtotalCandidates = new List<AmountCandidate>();
        var taxCandidates = new List<AmountCandidate>();
        var totalCandidates = new List<AmountCandidate>();

        bool sawInvalidSubtotal = false;
        bool sawInvalidTax = false;
        bool sawInvalidTotal = false;

        var consumedStandaloneLines = new HashSet<int>();
        var handledVerticalLabelLines = new HashSet<int>();

        // 0. Emparejamiento previo de bloques verticales apilados (N etiquetas consecutivas sin monto -> N importes independientes).
        // Evita que "IMPORTE TOTAL" capture el primer monto (Subtotal) cuando etiquetas e importes están apilados en bloques.
        TryExtractVerticalSummaryBlocks(
            lines,
            profile,
            receipt,
            subtotalCandidates,
            taxCandidates,
            totalCandidates,
            consumedStandaloneLines,
            handledVerticalLabelLines,
            ref sawInvalidSubtotal,
            ref sawInvalidTax,
            ref sawInvalidTotal);

        bool hasPositiveOtherTaxOps = HasPositiveNonSubtotalTaxOperations(lines);
        bool hasExplicitSubtotalLabel = false;

        // Analizar línea por línea para extraer exclusivamente importes explícitamente etiquetados.
        // Política OCR-02 / REC-OCR-01: nunca fabricar subtotal, IGV ni total por división entre 1.18, tasa asumida o resta.
        for (var i = 0; i < lines.Count; i++)
        {
            if (handledVerticalLabelLines.Contains(i))
            {
                continue;
            }

            var line = lines[i];

            // 1. Subtotal / Op. Gravada / Operaciones Gravadas / Base Imponible / Valor de Venta
            var subMatch = SubtotalLineRegex().Match(line);
            if (subMatch.Success && !IsExcludedSubtotalMatch(line, subMatch))
            {
                var subSegment = SliceUntilNextSummaryLabel(line, subMatch.Index + subMatch.Length, isTaxLabel: false);
                var subExtracted = ExtractStrictAmountFromSegment(
                    subSegment,
                    allowZero: true,
                    isTaxSegment: false,
                    out var subValue,
                    out var subInvalidReason,
                    out var subRawToken,
                    out var subAmbiguousRateWarning);
                if (!subExtracted && subInvalidReason is null && string.IsNullOrWhiteSpace(subRawToken))
                {
                    subValue = TryExtractAdjacentStandaloneAmount(lines, i, consumedStandaloneLines, allowZero: true, out subInvalidReason, out subRawToken);
                    subExtracted = subValue.HasValue;
                }

                if (subExtracted && subValue is >= 0m)
                {
                    bool isExplicitSub = ExplicitSubtotalOnlyRegex().IsMatch(subMatch.Value);
                    if (isExplicitSub)
                    {
                        hasExplicitSubtotalLabel = true;
                    }

                    int priority = isExplicitSub && hasPositiveOtherTaxOps
                        ? 3
                        : (HighPrioritySubtotalRegex().IsMatch(subMatch.Value) ? 2 : 1);
                    bool hasDec = subRawToken is not null && (subRawToken.Contains('.') || subRawToken.Contains(','));
                    subtotalCandidates.Add(new AmountCandidate(subValue.Value, priority, priority >= 2 ? 0.92 : 0.88, hasDec, false, subRawToken));
                }
                else if (subInvalidReason is not null)
                {
                    sawInvalidSubtotal = true;
                    AddWarningOnce(receipt, $"Importe de Subtotal rechazado por formato/rango inválido ('{subRawToken}': {subInvalidReason}).");
                }
            }

            // 2. IGV / I.G.V. / IMPUESTO GENERAL A LAS VENTAS explícito
            var taxMatch = TaxLineRegex().Match(line);
            if (taxMatch.Success && !IsExcludedTaxMatch(line, taxMatch))
            {
                var taxSegment = SliceUntilNextSummaryLabel(line, taxMatch.Index + taxMatch.Length, isTaxLabel: true);
                var taxSegmentWithoutPercent = PercentTokenRegex().Replace(taxSegment, " ");
                var taxExtracted = ExtractStrictAmountFromSegment(
                    taxSegmentWithoutPercent,
                    allowZero: true,
                    isTaxSegment: true,
                    out var taxValue,
                    out var taxInvalidReason,
                    out var taxRawToken,
                    out var taxAmbiguousRateWarning);
                if (!taxExtracted && taxInvalidReason is null && string.IsNullOrWhiteSpace(taxRawToken))
                {
                    taxValue = TryExtractAdjacentStandaloneAmount(lines, i, consumedStandaloneLines, allowZero: true, out taxInvalidReason, out taxRawToken);
                    taxExtracted = taxValue.HasValue;
                }

                if (taxExtracted && taxValue.HasValue && taxValue.Value >= 0m)
                {
                    bool hasDec = taxRawToken is not null && (taxRawToken.Contains('.') || taxRawToken.Contains(','));
                    double conf = taxAmbiguousRateWarning is not null ? 0.50 : 0.92;
                    taxCandidates.Add(new AmountCandidate(taxValue.Value, 2, conf, hasDec, taxAmbiguousRateWarning is not null, taxRawToken));
                    if (taxAmbiguousRateWarning is not null)
                    {
                        AddWarningOnce(receipt, taxAmbiguousRateWarning);
                    }
                }
                else if (taxInvalidReason is not null)
                {
                    sawInvalidTax = true;
                    AddWarningOnce(receipt, $"Importe de {profile.TaxLabel} rechazado por formato/rango inválido ('{taxRawToken}': {taxInvalidReason}).");
                }
            }

            // 3. Importe Total / Total a Pagar / Total Neto Recibido / Total S/
            var totalMatch = TotalLineRegex().Match(line);
            if (totalMatch.Success && !IsExcludedTotalMatch(line, totalMatch))
            {
                var totalSegment = SliceUntilNextSummaryLabel(line, totalMatch.Index + totalMatch.Length, isTaxLabel: false);
                var totalExtracted = ExtractStrictAmountFromSegment(
                    totalSegment,
                    allowZero: false,
                    isTaxSegment: false,
                    out var totalValue,
                    out var totalInvalidReason,
                    out var totalRawToken,
                    out _);
                if (!totalExtracted && totalInvalidReason is null && string.IsNullOrWhiteSpace(totalRawToken))
                {
                    totalValue = TryExtractAdjacentStandaloneAmount(lines, i, consumedStandaloneLines, allowZero: false, out totalInvalidReason, out totalRawToken);
                    totalExtracted = totalValue.HasValue;
                }

                if (totalExtracted && totalValue is > 0m)
                {
                    int priority = GetTotalLabelPriority(line, totalMatch.Value);
                    double conf = priority switch
                    {
                        3 => 0.95,
                        2 => 0.92,
                        _ => 0.88
                    };
                    bool hasDec = totalRawToken is not null && (totalRawToken.Contains('.') || totalRawToken.Contains(','));
                    totalCandidates.Add(new AmountCandidate(totalValue.Value, priority, conf, hasDec, false, totalRawToken));
                }
                else if (totalInvalidReason is not null)
                {
                    sawInvalidTotal = true;
                    AddWarningOnce(receipt, $"Importe Total rechazado por formato/rango inválido ('{totalRawToken}': {totalInvalidReason}).");
                }
            }
        }

        var (subtotal, subtotalConf, subtotalConflict) = ResolveAmountCandidates(subtotalCandidates, "Subtotal", receipt);
        if (subtotal.HasValue && hasPositiveOtherTaxOps && !hasExplicitSubtotalLabel)
        {
            // Cuando existen operaciones exoneradas/inafectas/gratuitas positivas (> 0) y solo se reconoció Op. Gravadas,
            // no asumir con alta confianza que Op. Gravadas equivale al subtotal completo del documento.
            subtotalConf = Math.Min(subtotalConf, 0.65);
            AddWarningOnce(receipt, "El comprobante incluye operaciones exoneradas, inafectas o gratuitas positivas; Op. Gravadas podría no equivaler al subtotal completo; requiere revisión.");
        }

        var (total, totalConf, totalConflict) = ResolveAmountCandidates(totalCandidates, "Total", receipt);

        // Validar candidatos de IGV ambiguos sin separador decimal (ej. "IGV 137" en comprobante de Total 9.00)
        // y desambiguar tasa omitida sin % (ej. "IGV 18 2.50") usando únicamente evidencia del documento sin fabricar importes.
        if (taxCandidates.Count > 0)
        {
            for (var idx = taxCandidates.Count - 1; idx >= 0; idx--)
            {
                var cand = taxCandidates[idx];

                // Caso REG-OCR-04 ("IGV 137"): entero de 3+ dígitos sin separador decimal.
                // Nunca insertar separadores decimales arbitrarios ni asumir 1.37 / 13.70 / 137.00 sin evidencia.
                if (!cand.HasExplicitDecimals && cand.Value >= 100m)
                {
                    bool verifiedByExactSum = subtotal.HasValue && total.HasValue &&
                                              Math.Abs((subtotal.Value + cand.Value) - total.Value) <= 0.01m;
                    if (!verifiedByExactSum)
                    {
                        if (total.HasValue && cand.Value >= total.Value)
                        {
                            sawInvalidTax = true;
                            AddWarningOnce(receipt, $"Importe de {profile.TaxLabel} ambiguo sin separador decimal ('{cand.RawToken ?? cand.Value.ToString(CultureInfo.InvariantCulture)}'); requiere revisión.");
                            taxCandidates.RemoveAt(idx);
                            continue;
                        }

                        // Menor al total pero entero >= 100 sin decimales y sin suma verificada: conservar con confianza baja y advertencia.
                        taxCandidates[idx] = cand with { Confidence = Math.Min(cand.Confidence, 0.50) };
                        AddWarningOnce(receipt, $"Importe de {profile.TaxLabel} sin separador decimal ('{cand.RawToken ?? cand.Value.ToString(CultureInfo.InvariantCulture)}') es ambiguo; requiere revisión.");
                    }
                }

                // Caso REG-OCR-04 ("IGV 18 2.50" donde OCR omitió %): si el candidato decimal tiene soporte contextual,
                // restaurar confianza normal y limpiar advertencia de ambigüedad; si no, mantenerlo dudoso (0.50).
                if (cand.WasRateSkipped)
                {
                    bool supportedByTotal = (total.HasValue && 18m >= total.Value && cand.Value < total.Value) ||
                                            (subtotal.HasValue && total.HasValue && Math.Abs((subtotal.Value + cand.Value) - total.Value) <= 0.01m);
                    if (supportedByTotal)
                    {
                        taxCandidates[idx] = cand with { Confidence = 0.88 };
                        receipt.ValidationWarnings.RemoveAll(w => w.Contains("Posible confusión entre tasa tributaria", StringComparison.OrdinalIgnoreCase));
                    }
                }
            }
        }

        var (taxAmount, taxConf, taxConflict) = ResolveAmountCandidates(taxCandidates, profile.TaxLabel, receipt);

        // 4. Respaldo desde el importe explícito en letras ("SON: NUEVE Y 00/100 SOLES") si no hubo Total numérico ni Total inválido
        var wordsTotal = TryExtractAmountFromSpanishWords(lines);
        if (wordsTotal.HasValue && (!IsValidAuthorizedAmount(wordsTotal.Value, allowZero: false)))
        {
            wordsTotal = null;
        }

        if (!total.HasValue && !sawInvalidTotal && wordsTotal is > 0m)
        {
            total = wordsTotal;
            totalConf = 0.88;
        }
        else if (wordsTotal is > 0m && total.HasValue && Math.Abs(total.Value - wordsTotal.Value) > 0.01m)
        {
            // No sobrescribir silenciosamente usando 18%; advertir discrepancia y reducir confianza.
            totalConf = Math.Min(totalConf, 0.60);
            AddWarningOnce(receipt, $"Discrepancia entre el Total numérico ({total.Value:0.00}) y el importe en letras ({wordsTotal.Value:0.00}); requiere revisión.");
        }

        // 5. Respaldo desde medios de pago explícitos ("YAPE 9.00", "PLIN 9.00", "PAGOS REALIZADOS ... 9.00") solo si no hubo Total numérico ni inválido
        if (!total.HasValue && !sawInvalidTotal)
        {
            var paymentTotal = TryExtractPaymentLineAmount(lines);
            if (paymentTotal is > 0m && IsValidAuthorizedAmount(paymentTotal.Value, allowZero: false))
            {
                total = paymentTotal;
                totalConf = 0.85;
            }
        }

        // 6. Respaldo desde la suma de ítems únicamente cuando no existió Total ni Subtotal ni IGV (evita fabricar Total en OCR-F19)
        if (!total.HasValue && !sawInvalidTotal && !subtotal.HasValue && !taxAmount.HasValue && receipt.Items.Count > 0)
        {
            var itemsSum = Math.Round(receipt.Items.Sum(it => it.TotalPrice), 2, MidpointRounding.AwayFromZero);
            if (itemsSum > 0m && IsValidAuthorizedAmount(itemsSum, allowZero: false))
            {
                total = itemsSum;
                totalConf = 0.80;
            }
        }

        // 7. Si hubo rechazo de importe inválido y ningún candidato válido lo reemplazó, asegurar confianza 0.0
        if (sawInvalidSubtotal && !subtotal.HasValue) subtotalConf = 0.0;
        if (sawInvalidTax && !taxAmount.HasValue) taxConf = 0.0;
        if (sawInvalidTotal && !total.HasValue) totalConf = 0.0;

        // 8. Validación de coherencia estrictamente NO mutante (sin fabricar faltantes, sin sobrescribir, sin elevar confianza)
        receipt.Subtotal = subtotal;
        receipt.TaxAmount = taxAmount;
        receipt.Total = total;

        receipt.FieldConfidences[ReceiptFieldNames.Subtotal] = subtotal.HasValue ? subtotalConf : 0.0;
        receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = taxAmount.HasValue ? taxConf : 0.0;
        receipt.FieldConfidences[ReceiptFieldNames.Total] = total.HasValue ? totalConf : 0.0;

        ValidateFinancialCoherenceWithoutMutation(fullText, profile, receipt, subtotalConflict || taxConflict || totalConflict);
    }

    private static void TryExtractVerticalSummaryBlocks(
        IReadOnlyList<string> lines,
        ICountryReceiptProfile profile,
        ReceiptData receipt,
        List<AmountCandidate> subtotalCandidates,
        List<AmountCandidate> taxCandidates,
        List<AmountCandidate> totalCandidates,
        HashSet<int> consumedStandaloneLines,
        HashSet<int> handledVerticalLabelLines,
        ref bool sawInvalidSubtotal,
        ref bool sawInvalidTax,
        ref bool sawInvalidTotal)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var firstSlot = ClassifyLabelOnlySummaryLine(lines[i]);
            if (firstSlot == VerticalSummarySlotKind.None)
            {
                continue;
            }

            var blockSlots = new List<(int LineIndex, VerticalSummarySlotKind Kind, string Line)> { (i, firstSlot, lines[i]) };
            int j = i + 1;
            while (j < lines.Count)
            {
                var nextSlot = ClassifyLabelOnlySummaryLine(lines[j]);
                if (nextSlot == VerticalSummarySlotKind.None)
                {
                    break;
                }

                blockSlots.Add((j, nextSlot, lines[j]));
                j++;
            }

            // Solo aplica si existen al menos 2 etiquetas consecutivas apiladas sin importe en su misma línea.
            if (blockSlots.Count < 2)
            {
                continue;
            }

            // Contar los importes independientes inmediatamente posteriores al bloque de etiquetas.
            var amountRows = new List<(int LineIndex, decimal? Value, string? InvalidReason, string? RawToken)>();
            int k = j;
            while (k < lines.Count && !consumedStandaloneLines.Contains(k))
            {
                if (TryExtractStrictStandaloneLineAmount(lines[k], allowZero: true, out var val, out var reason, out var token))
                {
                    amountRows.Add((k, val, null, token));
                    k++;
                }
                else if (reason is not null)
                {
                    amountRows.Add((k, null, reason, token));
                    k++;
                }
                else
                {
                    break;
                }
            }

            if (amountRows.Count == 0)
            {
                i = j - 1;
                continue;
            }

            // Marcar las etiquetas del bloque para que el lazo línea por línea no asocie erróneamente
            // el primer importe del bloque (Subtotal) a la última etiqueta (Total).
            foreach (var slot in blockSlots)
            {
                handledVerticalLabelLines.Add(slot.LineIndex);
            }

            if (amountRows.Count != blockSlots.Count)
            {
                // Bloque vertical ambiguo (N etiquetas != M importes): no adivinar ni fabricar.
                foreach (var row in amountRows)
                {
                    consumedStandaloneLines.Add(row.LineIndex);
                }

                AddWarningOnce(
                    receipt,
                    $"Bloque vertical de resumen tributario ambiguo ({blockSlots.Count} etiquetas frente a {amountRows.Count} importes); requiere revisión.");
                sawInvalidSubtotal = sawInvalidSubtotal || blockSlots.Any(s => s.Kind == VerticalSummarySlotKind.Subtotal);
                sawInvalidTax = sawInvalidTax || blockSlots.Any(s => s.Kind == VerticalSummarySlotKind.Tax);
                sawInvalidTotal = sawInvalidTotal || blockSlots.Any(s => s.Kind == VerticalSummarySlotKind.Total);
                i = k - 1;
                continue;
            }

            // Emparejamiento 1-a-1 determinista por orden posicional exacto.
            for (var idx = 0; idx < blockSlots.Count; idx++)
            {
                var slot = blockSlots[idx];
                var row = amountRows[idx];
                consumedStandaloneLines.Add(row.LineIndex);

                bool hasDec = row.RawToken is not null && (row.RawToken.Contains('.') || row.RawToken.Contains(','));

                switch (slot.Kind)
                {
                    case VerticalSummarySlotKind.Subtotal:
                        if (row.Value is >= 0m)
                        {
                            subtotalCandidates.Add(new AmountCandidate(row.Value.Value, 2, 0.88, hasDec, false, row.RawToken));
                        }
                        else if (row.InvalidReason is not null)
                        {
                            sawInvalidSubtotal = true;
                            AddWarningOnce(receipt, $"Importe de Subtotal rechazado por formato/rango inválido ('{row.RawToken}': {row.InvalidReason}).");
                        }
                        break;

                    case VerticalSummarySlotKind.Tax:
                        if (row.Value is >= 0m)
                        {
                            taxCandidates.Add(new AmountCandidate(row.Value.Value, 2, 0.88, hasDec, false, row.RawToken));
                        }
                        else if (row.InvalidReason is not null)
                        {
                            sawInvalidTax = true;
                            AddWarningOnce(receipt, $"Importe de {profile.TaxLabel} rechazado por formato/rango inválido ('{row.RawToken}': {row.InvalidReason}).");
                        }
                        break;

                    case VerticalSummarySlotKind.Total:
                        if (row.Value is > 0m)
                        {
                            int prio = GetTotalLabelPriority(slot.Line, slot.Line);
                            totalCandidates.Add(new AmountCandidate(row.Value.Value, prio, 0.90, hasDec, false, row.RawToken));
                        }
                        else
                        {
                            sawInvalidTotal = true;
                            if (row.InvalidReason is not null)
                            {
                                AddWarningOnce(receipt, $"Importe Total rechazado por formato/rango inválido ('{row.RawToken}': {row.InvalidReason}).");
                            }
                        }
                        break;
                }
            }

            i = k - 1;
        }
    }

    private static VerticalSummarySlotKind ClassifyLabelOnlySummaryLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return VerticalSummarySlotKind.None;
        }

        // Verificar si es etiqueta de Subtotal, IGV, Total u otro concepto de resumen SIN importe en la misma línea.
        var subMatch = SubtotalLineRegex().Match(line);
        if (subMatch.Success && !IsExcludedSubtotalMatch(line, subMatch))
        {
            var tail = SliceUntilNextSummaryLabel(line, subMatch.Index + subMatch.Length, isTaxLabel: false);
            return IsEmptyOrQualifierOnlySegment(tail) ? VerticalSummarySlotKind.Subtotal : VerticalSummarySlotKind.None;
        }

        var taxMatch = TaxLineRegex().Match(line);
        if (taxMatch.Success && !IsExcludedTaxMatch(line, taxMatch))
        {
            var tail = PercentTokenRegex().Replace(SliceUntilNextSummaryLabel(line, taxMatch.Index + taxMatch.Length, isTaxLabel: true), " ");
            return IsEmptyOrQualifierOnlySegment(tail) ? VerticalSummarySlotKind.Tax : VerticalSummarySlotKind.None;
        }

        var totalMatch = TotalLineRegex().Match(line);
        if (totalMatch.Success && !IsExcludedTotalMatch(line, totalMatch))
        {
            var tail = SliceUntilNextSummaryLabel(line, totalMatch.Index + totalMatch.Length, isTaxLabel: false);
            return IsEmptyOrQualifierOnlySegment(tail) ? VerticalSummarySlotKind.Total : VerticalSummarySlotKind.None;
        }

        if (NonSubtotalConceptRegex().IsMatch(line) || OtherChargesRegex().IsMatch(line))
        {
            var cleaned = PercentTokenRegex().Replace(line, " ");
            if (!StrictAmountTokenCandidateRegex().IsMatch(NormalizeNoisyAmountSegment(cleaned)))
            {
                return VerticalSummarySlotKind.OtherSummary;
            }
        }

        return VerticalSummarySlotKind.None;
    }

    private static bool TryRecoverMissingAmountsFromSpatialLines(
        IReadOnlyList<OcrLine> ocrLines,
        ICountryReceiptProfile profile,
        ReceiptData receipt)
    {
        var labelEntries = new List<(int Index, VerticalSummarySlotKind Kind, string Line, OcrBoundingBox Box, float CenterY)>();
        var amountEntries = new List<(int Index, decimal Value, string RawToken, OcrBoundingBox Box, float CenterY)>();

        for (var i = 0; i < ocrLines.Count; i++)
        {
            var line = ocrLines[i];
            if (line is null || string.IsNullOrWhiteSpace(line.Text) || line.BoundingBox.Width <= 0f || line.BoundingBox.Height <= 0f)
            {
                continue;
            }

            var centerY = line.BoundingBox.Y + (line.BoundingBox.Height * 0.5f);
            var slot = ClassifyLabelOnlySummaryLine(line.Text);
            if (slot != VerticalSummarySlotKind.None)
            {
                labelEntries.Add((i, slot, line.Text, line.BoundingBox, centerY));
                continue;
            }

            if (TryExtractStrictStandaloneLineAmount(line.Text, allowZero: true, out var val, out _, out var rawToken) &&
                val.HasValue && rawToken is not null)
            {
                amountEntries.Add((i, val.Value, rawToken, line.BoundingBox, centerY));
            }
        }

        if (labelEntries.Count == 0 || amountEntries.Count == 0)
        {
            return false;
        }

        bool recovered = false;
        var usedAmountIndices = new HashSet<int>();

        foreach (var label in labelEntries)
        {
            bool needsField = label.Kind switch
            {
                VerticalSummarySlotKind.Subtotal => !receipt.Subtotal.HasValue,
                VerticalSummarySlotKind.Tax => !receipt.TaxAmount.HasValue && receipt.DocumentType != ReceiptDocumentType.ReciboPorHonorarios,
                VerticalSummarySlotKind.Total => !receipt.Total.HasValue,
                _ => false
            };

            if (!needsField)
            {
                continue;
            }

            int bestAmtIdx = -1;
            float bestDeltaY = float.MaxValue;
            decimal bestVal = 0m;
            string bestRaw = string.Empty;

            foreach (var amt in amountEntries)
            {
                if (usedAmountIndices.Contains(amt.Index))
                {
                    continue;
                }

                // El importe debe estar estrictamente a la derecha de la etiqueta
                if (amt.Box.X <= label.Box.X + (label.Box.Width * 0.4f))
                {
                    continue;
                }

                var maxVertTol = Math.Max(10f, Math.Max(label.Box.Height, amt.Box.Height) * 0.90f);
                var deltaY = Math.Abs(amt.CenterY - label.CenterY);
                if (deltaY > maxVertTol || deltaY >= bestDeltaY)
                {
                    continue;
                }

                // Verificar exclusividad vertical: ninguna otra etiqueta de resumen (incluidas Exonerada/ICBPER/Redondeo)
                // puede estar más cerca verticalmente de este importe.
                bool anotherLabelCloser = labelEntries.Any(other =>
                    other.Index != label.Index &&
                    Math.Abs(amt.CenterY - other.CenterY) < deltaY - 1.0f);

                if (anotherLabelCloser)
                {
                    continue;
                }

                if (label.Kind == VerticalSummarySlotKind.Total && amt.Value <= 0m)
                {
                    continue;
                }

                bestDeltaY = deltaY;
                bestAmtIdx = amt.Index;
                bestVal = amt.Value;
                bestRaw = amt.RawToken;
            }

            if (bestAmtIdx < 0)
            {
                continue;
            }

            usedAmountIndices.Add(bestAmtIdx);

            // Evitar enteros >= 100 sin separador decimal como IGV sin evidencia
            if (label.Kind == VerticalSummarySlotKind.Tax &&
                !bestRaw.Contains('.') && !bestRaw.Contains(',') && bestVal >= 100m)
            {
                continue;
            }

            switch (label.Kind)
            {
                case VerticalSummarySlotKind.Subtotal:
                    receipt.Subtotal = bestVal;
                    receipt.FieldConfidences[ReceiptFieldNames.Subtotal] = 0.88;
                    recovered = true;
                    break;

                case VerticalSummarySlotKind.Tax:
                    receipt.TaxAmount = bestVal;
                    receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = 0.88;
                    recovered = true;
                    break;

                case VerticalSummarySlotKind.Total:
                    receipt.Total = bestVal;
                    receipt.FieldConfidences[ReceiptFieldNames.Total] = 0.88;
                    recovered = true;
                    break;
            }
        }

        return recovered;
    }

    private static bool HasPositiveNonSubtotalTaxOperations(IReadOnlyList<string> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var match = NonSubtotalTaxOperationLineRegex().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var tail = SliceUntilNextSummaryLabel(line, match.Index + match.Length, isTaxLabel: false);
            if (ExtractStrictAmountFromSegment(tail, allowZero: true, isTaxSegment: false, out var val, out _, out _, out _) &&
                val is > 0m)
            {
                return true;
            }

            if (i + 1 < lines.Count &&
                !IsSummaryOrFooterLine(lines[i + 1]) &&
                TryExtractStrictStandaloneLineAmount(lines[i + 1], allowZero: true, out var nextVal, out _, out _) &&
                nextVal is > 0m)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFollowedByNonCurrencyWord(string normalized, int endIdx)
    {
        if (endIdx < 0 || endIdx >= normalized.Length)
        {
            return false;
        }

        var tail = normalized[endIdx..];
        var wordMatch = FollowingAlphaWordRegex().Match(tail);
        if (!wordMatch.Success)
        {
            return false;
        }

        var word = wordMatch.Groups[1].Value;
        if (word.Equals("SOLES", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("PEN", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("USD", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("EUR", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("EUROS", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("DOLARES", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("DÓLARES", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("NUEVOS", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("MN", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool IsEmptyOrQualifierOnlySegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return true;
        }

        var normalized = NormalizeNoisyAmountSegment(segment);
        if (StrictAmountTokenCandidateRegex().IsMatch(normalized))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(StripCurrencyAndSeparators(normalized));
    }

    private static (decimal? Value, double Confidence, bool HasConflict) ResolveAmountCandidates(
        List<AmountCandidate> candidates,
        string fieldLabel,
        ReceiptData receipt)
    {
        if (candidates.Count == 0)
        {
            return (null, 0.0, false);
        }

        var distinctAll = candidates.Select(c => c.Value).Distinct().ToList();
        if (distinctAll.Count == 1)
        {
            var best = candidates.OrderByDescending(c => c.Priority).ThenByDescending(c => c.Confidence).First();
            return (best.Value, best.Confidence, false);
        }

        var maxPriority = candidates.Max(c => c.Priority);
        var topPriorityCandidates = candidates.Where(c => c.Priority == maxPriority).ToList();
        var distinctTop = topPriorityCandidates.Select(c => c.Value).Distinct().ToList();

        if (distinctTop.Count == 1)
        {
            var best = topPriorityCandidates[^1];
            return (best.Value, best.Confidence, false);
        }

        // Múltiples candidatos distintos con igual prioridad máxima: NO seleccionar por heurística de IGV 18%.
        // Conservar selección determinista (último candidato de mayor prioridad) con confianza reducida y advertencia explícita.
        var selected = topPriorityCandidates[^1];
        var formatted = string.Join(", ", distinctTop.Select(v => v.ToString("0.00", CultureInfo.InvariantCulture)));
        AddWarningOnce(receipt, $"Se detectaron múltiples candidatos incompatibles para {fieldLabel} ({formatted}); requiere revisión.");
        return (selected.Value, Math.Min(selected.Confidence, 0.50), true);
    }

    private static void ValidateFinancialCoherenceWithoutMutation(
        string fullText,
        ICountryReceiptProfile profile,
        ReceiptData receipt,
        bool hasCandidateConflict)
    {
        var subtotal = receipt.Subtotal;
        var taxAmount = receipt.TaxAmount;
        var total = receipt.Total;

        var subtotalConf = receipt.GetFieldConfidence(ReceiptFieldNames.Subtotal);
        var taxConf = receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount);
        var totalConf = receipt.GetFieldConfidence(ReceiptFieldNames.Total);

        // Un Recibo por Honorarios con IGV positivo reconocido explícitamente debe conservar el valor para que
        // la validación financiera detecte la contradicción sin silenciarla ni reclasificar el documento.
        if (receipt.DocumentType == ReceiptDocumentType.ReciboPorHonorarios && taxAmount is > 0m)
        {
            taxConf = Math.Min(taxConf, 0.50);
            AddWarningOnce(receipt, $"Se reconoció {profile.TaxLabel} positivo ({taxAmount.Value:0.00}) en un Recibo por Honorarios; requiere revisión.");
        }

        if (subtotal.HasValue && total.HasValue && subtotal.Value > total.Value)
        {
            subtotalConf = Math.Min(subtotalConf, 0.55);
            totalConf = Math.Min(totalConf, 0.65);
            AddWarningOnce(receipt, $"El Subtotal reconocido ({subtotal.Value:0.00}) supera el Total ({total.Value:0.00}).");
        }

        if (taxAmount is > 0m && total.HasValue && taxAmount.Value >= total.Value)
        {
            taxConf = Math.Min(taxConf, 0.55);
            totalConf = Math.Min(totalConf, 0.65);
            AddWarningOnce(receipt, $"El {profile.TaxLabel} reconocido ({taxAmount.Value:0.00}) es igual o superior al Total ({total.Value:0.00}).");
        }

        if (subtotal.HasValue && taxAmount.HasValue && total.HasValue)
        {
            var expectedTotal = subtotal.Value + taxAmount.Value;
            var discrepancy = Math.Abs(total.Value - expectedTotal);

            if (discrepancy > 0.01m)
            {
                subtotalConf = Math.Min(subtotalConf, 0.60);
                taxConf = Math.Min(taxConf, 0.60);
                totalConf = Math.Min(totalConf, 0.65);
                AddWarningOnce(
                    receipt,
                    $"La suma de Subtotal ({subtotal.Value:0.00}) + {profile.TaxLabel} ({taxAmount.Value:0.00}) = {expectedTotal:0.00} no coincide con el Total ({total.Value:0.00}).");
            }
            else if (discrepancy == 0.01m && !HasOneCentRoundingEvidence(subtotal.Value, taxAmount.Value, total.Value))
            {
                subtotalConf = Math.Min(subtotalConf, 0.65);
                taxConf = Math.Min(taxConf, 0.65);
                totalConf = Math.Min(totalConf, 0.68);
                AddWarningOnce(
                    receipt,
                    $"La suma de Subtotal ({subtotal.Value:0.00}) + {profile.TaxLabel} ({taxAmount.Value:0.00}) difiere en 0.01 del Total ({total.Value:0.00}) sin evidencia de redondeo.");
            }
        }

        // Nunca elevar confianza por coherencia aritmética ni sobreponerla a conflictos previos.
        if (hasCandidateConflict)
        {
            if (subtotal.HasValue) subtotalConf = Math.Min(subtotalConf, 0.70);
            if (taxAmount.HasValue) taxConf = Math.Min(taxConf, 0.70);
            if (total.HasValue) totalConf = Math.Min(totalConf, 0.70);
        }

        receipt.FieldConfidences[ReceiptFieldNames.Subtotal] = subtotal.HasValue ? subtotalConf : 0.0;
        receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = taxAmount.HasValue ? taxConf : 0.0;
        receipt.FieldConfidences[ReceiptFieldNames.Total] = total.HasValue ? totalConf : 0.0;
    }

    private static bool HasOneCentRoundingEvidence(decimal subtotal, decimal taxAmount, decimal total)
    {
        if (subtotal <= 0m || taxAmount <= 0m || total <= 0m)
        {
            return false;
        }

        if (Math.Abs((subtotal + taxAmount) - total) != 0.01m)
        {
            return false;
        }

        return MatchesSubCentRoundingForRate(subtotal, taxAmount, 0.18m) ||
               MatchesSubCentRoundingForRate(subtotal, taxAmount, 0.10m);
    }

    private static bool MatchesSubCentRoundingForRate(decimal subtotal, decimal taxAmount, decimal rate)
    {
        var exact = subtotal * rate;
        if (decimal.Round(exact, 2, MidpointRounding.AwayFromZero) == exact)
        {
            return false;
        }

        var rounded = decimal.Round(exact, 2, MidpointRounding.AwayFromZero);
        return Math.Abs(rounded - taxAmount) <= 0.01m;
    }

    private static int GetTotalLabelPriority(string line, string matchedLabel)
    {
        if (HighestPriorityTotalRegex().IsMatch(line) || HighestPriorityTotalRegex().IsMatch(matchedLabel))
        {
            return 3;
        }

        if (MediumPriorityTotalRegex().IsMatch(line) || MediumPriorityTotalRegex().IsMatch(matchedLabel))
        {
            return 2;
        }

        return 1;
    }

    private static void AddWarningOnce(ReceiptData receipt, string message)
    {
        if (!receipt.ValidationWarnings.Any(w => string.Equals(w, message, StringComparison.Ordinal)))
        {
            receipt.ValidationWarnings.Add(message);
        }
    }

    private static List<ReceiptItem> ExtractItems(
        IReadOnlyList<string> lines,
        decimal? receiptTotal,
        out double confidence)
    {
        var items = new List<ReceiptItem>();
        confidence = 0.0;
        var consumedDescriptionLines = new HashSet<int>();

        for (var i = 0; i < lines.Count; i++)
        {
            if (consumedDescriptionLines.Contains(i))
            {
                continue;
            }

            // Al ingresar al bloque de resumen tributario o pie de pagos (Op. Gravadas, Subtotal, IGV, Total, Tipo de pago),
            // detener la extracción de productos para jamás convertir totales ni medios de pago en ítems.
            if (IsSummaryOrFooterLine(lines[i]))
            {
                break;
            }

            // Limpiar posibles restos de encabezados de columna ("Cant Precio", "Jescripción") si el OCR los unió por inclinación
            var rawLine = StripTableHeaderTokens(lines[i].Trim());
            if (rawLine.Length < 4 ||
                IsNonItemLine(rawLine) ||
                IsHeaderNoiseLine(rawLine) ||
                ItemTableHeaderRegex().IsMatch(rawLine) ||
                CustomerOrDocHeaderEndRegex().IsMatch(rawLine))
            {
                continue;
            }

            var line = NormalizeNoisyAmountSegment(TrimTrailingDecimalPunctuation(rawLine));

            // Patrón 1: Línea tabular completa: "2 [UND] DESCRIPCION DEL PRODUCTO 15.00 30.00"
            var tabularMatch = TabularItemWithUnitAndTotalRegex().Match(line);
            if (tabularMatch.Success &&
                TryParseDecimal(tabularMatch.Groups[1].Value, out var qty1) &&
                TryParseDecimal(tabularMatch.Groups[4].Value, out var unitPrice1) &&
                TryParseDecimal(tabularMatch.Groups[5].Value, out var totalPrice1) &&
                qty1 > 0 && totalPrice1 > 0)
            {
                var unit = string.IsNullOrWhiteSpace(tabularMatch.Groups[2].Value) ? null : tabularMatch.Groups[2].Value.ToUpperInvariant();
                var desc = CleanItemDescription(tabularMatch.Groups[3].Value);
                if (desc.Length >= 2 && !IsNonItemLine(desc))
                {
                    consumedDescriptionLines.Add(i);
                    desc = MergeAdjacentWrappedDescriptionLines(lines, ref i, desc, consumedDescriptionLines);
                    var mathMatches = Math.Abs((qty1 * unitPrice1) - totalPrice1) <= 0.15m;
                    items.Add(new ReceiptItem
                    {
                        Quantity = qty1,
                        Unit = unit,
                        Description = NormalizeProductOcrTypos(desc),
                        UnitPrice = unitPrice1,
                        TotalPrice = totalPrice1,
                        Confidence = mathMatches ? 0.95 : 0.82
                    });
                    continue;
                }
            }

            // Patrón 2: Formato térmico de 2 líneas (Línea actual = "2.000 UND x 4.50 9.00", Línea anterior = Descripción)
            var qtyXPriceMatch = ThermalMultiplierLineRegex().Match(line);
            if (qtyXPriceMatch.Success &&
                i > 0 &&
                TryParseDecimal(qtyXPriceMatch.Groups[1].Value, out var qty2) &&
                TryParseDecimal(qtyXPriceMatch.Groups[3].Value, out var unitPrice2) &&
                TryParseDecimal(qtyXPriceMatch.Groups[4].Value, out var totalPrice2) &&
                qty2 > 0 && totalPrice2 > 0)
            {
                var prevLine = CleanItemDescription(lines[i - 1]);
                if (prevLine.Length >= 2 && !IsNonItemLine(prevLine) && !ThermalMultiplierLineRegex().IsMatch(prevLine))
                {
                    consumedDescriptionLines.Add(i - 1);
                    consumedDescriptionLines.Add(i);
                    var unit = string.IsNullOrWhiteSpace(qtyXPriceMatch.Groups[2].Value) ? null : qtyXPriceMatch.Groups[2].Value.ToUpperInvariant();
                    items.Add(new ReceiptItem
                    {
                        Quantity = qty2,
                        Unit = unit,
                        Description = NormalizeProductOcrTypos(prevLine),
                        UnitPrice = unitPrice2,
                        TotalPrice = totalPrice2,
                        Confidence = 0.92
                    });
                    continue;
                }
            }

            // Patrón 3: Línea simple con cantidad inicial, descripción e importe/precio (ej. "3 DUCHAS A GAS S/. 400.00" o "1 MENU EJECUTIVO 18.00")
            var simpleQtyItemMatch = SimpleQtyDescriptionTotalRegex().Match(line);
            if (simpleQtyItemMatch.Success &&
                TryParseDecimal(simpleQtyItemMatch.Groups[1].Value, out var qty3) &&
                TryParseDecimal(simpleQtyItemMatch.Groups[4].Value, out var amount3) &&
                qty3 > 0 && qty3 <= 500 && amount3 > 0)
            {
                var unit = string.IsNullOrWhiteSpace(simpleQtyItemMatch.Groups[2].Value) ? null : simpleQtyItemMatch.Groups[2].Value.ToUpperInvariant();
                var desc = CleanItemDescription(simpleQtyItemMatch.Groups[3].Value);
                if (desc.Length >= 3 && desc.Any(char.IsLetter) && !IsNonItemLine(desc) && !IsHeaderNoiseLine(desc))
                {
                    consumedDescriptionLines.Add(i);
                    desc = MergeAdjacentWrappedDescriptionLines(lines, ref i, desc, consumedDescriptionLines);
                    var unitPrice3 = Math.Round(amount3 / qty3, 2);
                    items.Add(new ReceiptItem
                    {
                        Quantity = qty3,
                        Unit = unit,
                        Description = NormalizeProductOcrTypos(desc),
                        UnitPrice = unitPrice3,
                        TotalPrice = amount3,
                        Confidence = 0.88
                    });
                    continue;
                }
            }

            // Patrón 4: Formato "Descripción | Cant/Fracción | Precio" (ej. "BRONCO VELAMOX NF F10 9.00" o "500MG/8MG CAP CJAX50 PLCO F10 9.00")
            var descFirstMatch = DescriptionFirstItemRegex().Match(line);
            if (descFirstMatch.Success &&
                TryParseDecimal(descFirstMatch.Groups[4].Value, out var totalPrice4) &&
                totalPrice4 > 0)
            {
                var desc = CleanItemDescription(descFirstMatch.Groups[1].Value);
                if (desc.Length >= 3 && desc.Any(char.IsLetter) && !IsNonItemLine(desc) && !IsHeaderNoiseLine(desc) && !IsSummaryOrFooterLine(desc))
                {
                    var qtyToken = descFirstMatch.Groups[2].Value.Trim();
                    decimal qty4 = 1m;
                    string? unit4 = null;

                    if (qtyToken.StartsWith('F') || qtyToken.StartsWith('f'))
                    {
                        unit4 = NormalizeFractionToken(qtyToken);
                        qty4 = 1m;
                    }
                    else if (TryParseDecimal(qtyToken, out var parsedQty4) && parsedQty4 > 0 && parsedQty4 <= 500)
                    {
                        qty4 = parsedQty4;
                    }

                    decimal unitPrice4;
                    if (descFirstMatch.Groups[3].Success &&
                        TryParseDecimal(descFirstMatch.Groups[3].Value, out var explicitUnitPrice4) &&
                        explicitUnitPrice4 > 0)
                    {
                        unitPrice4 = explicitUnitPrice4;
                    }
                    else
                    {
                        unitPrice4 = Math.Round(totalPrice4 / qty4, 2);
                    }

                    consumedDescriptionLines.Add(i);
                    desc = MergeAdjacentWrappedDescriptionLines(lines, ref i, desc, consumedDescriptionLines);

                    items.Add(new ReceiptItem
                    {
                        Quantity = qty4,
                        Unit = unit4 ?? "UND",
                        Description = NormalizeProductOcrTypos(desc),
                        UnitPrice = unitPrice4,
                        TotalPrice = totalPrice4,
                        Confidence = 0.92
                    });
                    continue;
                }
            }

            // Patrón 4B: Descripción de producto con importe al final sin columna de cantidad legible (ej. "BRONCO VELAMOX NF 9.00" o "500MG/8MG CAP CJAX50 PLCO 9.00")
            var descPriceOnlyMatch = DescriptionWithTrailingPriceRegex().Match(line);
            if (descPriceOnlyMatch.Success &&
                TryParseDecimal(descPriceOnlyMatch.Groups[2].Value, out var totalPrice4B) &&
                totalPrice4B > 0)
            {
                var rawDesc4B = descPriceOnlyMatch.Groups[1].Value.Trim();
                string? unit4B = null;
                rawDesc4B = TrailingFractionCodeRegex().Replace(rawDesc4B, m =>
                {
                    unit4B ??= NormalizeFractionToken(m.Groups[1].Value);
                    return " ";
                }).Trim();

                var desc4B = CleanItemDescription(rawDesc4B);
                if (desc4B.Length >= 3 &&
                    desc4B.Count(char.IsLetter) >= 3 &&
                    !IsNonItemLine(desc4B) &&
                    !IsHeaderNoiseLine(desc4B) &&
                    !IsSummaryOrFooterLine(desc4B) &&
                    !ItemTableHeaderRegex().IsMatch(desc4B) &&
                    !CustomerOrDocHeaderEndRegex().IsMatch(desc4B))
                {
                    consumedDescriptionLines.Add(i);
                    desc4B = MergeAdjacentWrappedDescriptionLines(lines, ref i, desc4B, consumedDescriptionLines);

                    items.Add(new ReceiptItem
                    {
                        Quantity = 1m,
                        Unit = unit4B ?? "UND",
                        Description = NormalizeProductOcrTypos(desc4B),
                        UnitPrice = totalPrice4B,
                        TotalPrice = totalPrice4B,
                        Confidence = 0.88
                    });
                }
            }
        }

        // Patrón 5: Extracción multi-ítem por zona de tabla ("Descripción / Cant / Precio" .. "Op. Gravadas / Subtotal / Total").
        // Se ejecuta si no hubo ítems con precio O si quedaron líneas de productos en la zona de tabla sin absorber
        // (p. ej. un ítem cuyo precio impreso era ilegible junto a otros ítems sí leídos).
        var tableZoneItems = TryExtractTableZoneItems(lines, receiptTotal);
        if (tableZoneItems.Count > 0 &&
            (items.Count == 0 ||
             (tableZoneItems.Count > items.Count &&
              tableZoneItems.Count(it => it.TotalPrice > 0m) >= items.Count(it => it.TotalPrice > 0m))))
        {
            items = tableZoneItems;
        }

        if (items.Count > 0)
        {
            var avgItemConf = items.Average(it => it.Confidence);
            if (receiptTotal is > 0)
            {
                var sumItems = items.Sum(it => it.TotalPrice);
                if (Math.Abs(sumItems - receiptTotal.Value) <= 0.25m)
                {
                    avgItemConf = Math.Min(0.98, avgItemConf + 0.05);
                }
            }

            confidence = Math.Round(avgItemConf, 2);
        }

        return items;
    }

    private static string MergeAdjacentWrappedDescriptionLines(
        IReadOnlyList<string> lines,
        ref int currentIndex,
        string currentDescription,
        HashSet<int> consumedLines)
    {
        // 1. Buscar hacia arriba (máximo 1 línea inmediata anterior) ÚNICAMENTE cuando la línea actual
        // comienza como una continuación/especificación técnica (ej. "500MG/8MG CAP CJAX50 PLCO F10 9.00" debajo de "BRONCO VELAMOX NF"),
        // evitando absorber el producto anterior cuando la línea actual ya contiene su propio nombre de producto.
        var combined = currentDescription;
        if (StartsLikeSpecOrDosageContinuation(currentDescription))
        {
            var prevIdx = currentIndex - 1;
            if (prevIdx >= 0 &&
                !consumedLines.Contains(prevIdx) &&
                IsWrappedDescriptionContinuation(lines[prevIdx]) &&
                !HasClosedItemTail(lines[prevIdx]))
            {
                var cleanedPrev = CleanItemDescription(NormalizeProductOcrTypos(StripTableHeaderTokens(lines[prevIdx])));
                if (cleanedPrev.Length >= 2)
                {
                    combined = $"{cleanedPrev} {combined}";
                    consumedLines.Add(prevIdx);
                }
            }
        }

        // 2. Buscar hacia abajo (máximo 2 líneas de continuación envuelta), deteniéndose inmediatamente
        // si el ítem ya cerró con una cola de empaque/laboratorio (ej. CAJX60 GABLAN, TAB CAJX10 PLCO, MEDIFARMA, FCO.X15ML LABO)
        // para jamás absorber el siguiente producto de la boleta.
        int appendedCount = 0;
        while (appendedCount < 2 &&
               currentIndex + 1 < lines.Count &&
               !consumedLines.Contains(currentIndex + 1) &&
               !HasClosedItemTail(combined) &&
               IsWrappedDescriptionContinuation(lines[currentIndex + 1]) &&
               IsLikelyContinuationOfItem(combined, lines[currentIndex + 1], appendedCount))
        {
            var cleanedNext = CleanItemDescription(NormalizeProductOcrTypos(StripTableHeaderTokens(lines[currentIndex + 1])));
            if (cleanedNext.Length >= 2)
            {
                combined = $"{combined} {cleanedNext}";
                consumedLines.Add(currentIndex + 1);
                appendedCount++;
            }

            currentIndex++;
        }

        return combined;
    }

    private static bool ShouldAdoptSpatialItems(IReadOnlyList<ReceiptItem> spatialItems, IReadOnlyList<ReceiptItem> textItems)
    {
        if (spatialItems.Count == 0)
        {
            return false;
        }

        if (textItems.Count == 0)
        {
            return true;
        }

        int spatialPriced = spatialItems.Count(it => it.TotalPrice > 0m);
        int textPriced = textItems.Count(it => it.TotalPrice > 0m);

        // Adoptar el segmentado espacial cuando recupera más productos individuales distintos sin perder precios ya leídos,
        // o cuando conserva la misma cantidad de productos pero recupera más precios explícitos.
        if (spatialItems.Count > textItems.Count && spatialPriced >= textPriced)
        {
            return true;
        }

        if (spatialItems.Count == textItems.Count && spatialPriced > textPriced)
        {
            return true;
        }

        return false;
    }

    private static List<ReceiptItem> TryExtractTableZoneItemsWithBounds(
        IReadOnlyList<OcrLine> ocrLines,
        decimal? receiptTotal)
    {
        if (ocrLines.Count == 0)
        {
            return [];
        }

        var lineTexts = ocrLines.Select(l => l.Text?.Trim() ?? string.Empty).ToList();
        var boxes = ocrLines.Select(l => l.BoundingBox).ToList();
        return ExtractTableZoneItemsCore(lineTexts, boxes, receiptTotal);
    }

    private static List<ReceiptItem> TryExtractTableZoneItems(
        IReadOnlyList<string> lines,
        decimal? receiptTotal)
    {
        return ExtractTableZoneItemsCore(lines, null, receiptTotal);
    }

    private static List<ReceiptItem> ExtractTableZoneItemsCore(
        IReadOnlyList<string> lines,
        IReadOnlyList<OcrBoundingBox>? boxes,
        decimal? receiptTotal)
    {
        var result = new List<ReceiptItem>();
        if (lines.Count == 0)
        {
            return result;
        }

        var headerEndIdx = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (ItemTableHeaderRegex().IsMatch(trimmed))
            {
                headerEndIdx = i;
            }
            else if (headerEndIdx >= 0 && i - headerEndIdx > 2)
            {
                break;
            }
        }

        var footerStartIdx = -1;
        var searchStart = headerEndIdx >= 0 ? headerEndIdx + 1 : 0;
        for (var i = searchStart; i < lines.Count; i++)
        {
            if (IsSummaryOrFooterLine(lines[i]))
            {
                footerStartIdx = i;
                break;
            }
        }

        // Si el encabezado de la tabla ("Descripción | Cant | Precio") estaba recortado o ilegible,
        // delimitar el inicio de la zona de ítems justo después de la última línea de datos del cliente/documento.
        if (headerEndIdx < 0 && footerStartIdx > 1)
        {
            for (var i = 0; i < footerStartIdx; i++)
            {
                if (CustomerOrDocHeaderEndRegex().IsMatch(lines[i]) || IsHeaderNoiseLine(lines[i]))
                {
                    headerEndIdx = i;
                }
            }
        }

        if (headerEndIdx < 0 || footerStartIdx <= headerEndIdx + 1)
        {
            return result;
        }

        // Calcular espaciado vertical típico entre líneas dentro de la zona de tabla (si hay BoundingBox)
        float medianDeltaY = 0f;
        if (boxes is not null)
        {
            var deltas = new List<float>();
            float prevY = -1f;
            for (var i = headerEndIdx + 1; i < footerStartIdx; i++)
            {
                var t = StripTableHeaderTokens(lines[i].Trim());
                if (t.Length < 3 || !t.Any(char.IsLetter) || boxes[i].Height <= 0f)
                {
                    continue;
                }

                var y = boxes[i].Y;
                if (prevY >= 0f && y > prevY + 4f)
                {
                    deltas.Add(y - prevY);
                }

                prevY = y;
            }

            if (deltas.Count >= 2)
            {
                deltas.Sort();
                medianDeltaY = deltas[deltas.Count / 2];
            }
        }

        var itemStartLines = new List<int>();
        var itemLastLineIdx = new List<int>();
        var itemContinuationCount = new List<int>();

        for (var i = headerEndIdx + 1; i < footerStartIdx; i++)
        {
            var raw = StripTableHeaderTokens(lines[i].Trim());
            if (string.IsNullOrWhiteSpace(raw) ||
                ItemTableHeaderRegex().IsMatch(raw) ||
                CustomerOrDocHeaderEndRegex().IsMatch(raw) ||
                IsNonItemLine(raw) ||
                IsHeaderNoiseLine(raw))
            {
                continue;
            }

            var cleanedRaw = TrimTrailingDecimalPunctuation(raw);
            var normalized = NormalizeNoisyAmountSegment(cleanedRaw);

            // Descartar tokens numéricos sueltos sin descripción (ej. "1990", "600", "50", "s 70")
            // para no confundir ruido o enteros sin decimal con un producto nuevo ni inventar precios.
            if (!raw.Any(char.IsLetter) || raw.Count(char.IsLetter) < 2)
            {
                // Si es un precio decimal explícito suelto (ej. "9.00") inmediatamente después de un ítem sin precio,
                // asociarlo únicamente si está en la misma banda vertical (BoundingBox) o si no hay otros ítems.
                if (TryExtractStrictStandaloneLineAmount(cleanedRaw, allowZero: false, out var standalonePrice, out _, out var tok) &&
                    standalonePrice is > 0m &&
                    tok is not null && (tok.Contains('.') || tok.Contains(',')) &&
                    result.Count > 0 && result[^1].TotalPrice <= 0m)
                {
                    bool geometricallyAligned = boxes is null ||
                        Math.Abs((boxes[i].Y + boxes[i].Height * 0.5f) -
                                 (boxes[itemStartLines[^1]].Y + boxes[itemStartLines[^1]].Height * 0.5f)) <=
                        Math.Max(14f, boxes[itemStartLines[^1]].Height * 0.95f);

                    if (geometricallyAligned)
                    {
                        result[^1].TotalPrice = standalonePrice.Value;
                        result[^1].UnitPrice = result[^1].Quantity > 0m
                            ? Math.Round(standalonePrice.Value / result[^1].Quantity, 2)
                            : standalonePrice.Value;
                        result[^1].Confidence = 0.85;
                    }
                }

                continue;
            }

            // Código de fracción suelto (ej. "F10"): asociar al ítem actual si existe
            if (StandaloneFractionCodeRegex().IsMatch(raw))
            {
                if (result.Count > 0 && string.Equals(result[^1].Unit, "UND", StringComparison.OrdinalIgnoreCase))
                {
                    result[^1].Unit = NormalizeFractionToken(raw);
                }

                continue;
            }

            // Intentar parsear la línea como ítem explícito con precio (Patrones 1, 2, 3, 4, 4B)
            if (TryParseSinglePricedItemLine(normalized, out var pricedItem))
            {
                result.Add(pricedItem);
                itemStartLines.Add(i);
                itemLastLineIdx.Add(i);
                itemContinuationCount.Add(0);
                continue;
            }

            // Línea de texto sin precio explícito en esta línea: determinar si es continuación envuelta del ítem anterior
            // o el inicio de un nuevo producto individual.
            string? detectedUnit = null;
            var withoutFrac = TrailingFractionCodeRegex().Replace(normalized, m =>
            {
                detectedUnit ??= NormalizeFractionToken(m.Groups[1].Value);
                return " ";
            }).Trim();

            var cleanedDesc = CleanItemDescription(NormalizeProductOcrTypos(withoutFrac));
            if (cleanedDesc.Length < 3 || cleanedDesc.Count(char.IsLetter) < 2)
            {
                continue;
            }

            bool attachToPrevious = false;
            if (result.Count > 0)
            {
                var prevItem = result[^1];
                var prevLastIdx = itemLastLineIdx[^1];
                var prevContCount = itemContinuationCount[^1];

                bool prevClosed = HasClosedItemTail(prevItem.Description);
                bool widerGap = false;
                if (boxes is not null && medianDeltaY > 0f && boxes[i].Height > 0f && boxes[prevLastIdx].Height > 0f)
                {
                    float gap = boxes[i].Y - boxes[prevLastIdx].Y;
                    // Si la separación vertical supera claramente el interlineado envuelto típico, inicia un nuevo producto.
                    if (gap > medianDeltaY * 1.12f)
                    {
                        widerGap = true;
                    }
                }

                if (!prevClosed &&
                    !widerGap &&
                    prevContCount < 2 &&
                    IsLikelyContinuationOfItem(prevItem.Description, cleanedDesc, prevContCount))
                {
                    attachToPrevious = true;
                }
            }

            if (attachToPrevious)
            {
                result[^1].Description = $"{result[^1].Description} {cleanedDesc}".Trim();
                if (detectedUnit is not null && string.Equals(result[^1].Unit, "UND", StringComparison.OrdinalIgnoreCase))
                {
                    result[^1].Unit = detectedUnit;
                }

                itemLastLineIdx[^1] = i;
                itemContinuationCount[^1]++;
            }
            else
            {
                result.Add(new ReceiptItem
                {
                    Quantity = 1m,
                    Unit = detectedUnit ?? "UND",
                    Description = cleanedDesc,
                    UnitPrice = 0m,
                    TotalPrice = 0m,
                    Confidence = 0.72
                });
                itemStartLines.Add(i);
                itemLastLineIdx.Add(i);
                itemContinuationCount.Add(0);
            }
        }

        // Caso especial comprobante de 1 solo producto sin precio impreso en la línea del ítem pero con Total único:
        // No inventar precios en comprobantes multi-ítem (>= 2 productos); conservar 0.00 en ítems cuyo precio fue ilegible.
        return result;
    }

    private static bool TryParseSinglePricedItemLine(string normalizedLine, out ReceiptItem item)
    {
        item = null!;

        // Patrón 1: "2 [UND] DESCRIPCION 15.00 30.00"
        var tabularMatch = TabularItemWithUnitAndTotalRegex().Match(normalizedLine);
        if (tabularMatch.Success &&
            TryParseDecimal(tabularMatch.Groups[1].Value, out var qty1) &&
            TryParseDecimal(tabularMatch.Groups[4].Value, out var unitPrice1) &&
            TryParseDecimal(tabularMatch.Groups[5].Value, out var totalPrice1) &&
            qty1 > 0 && totalPrice1 > 0)
        {
            var unit = string.IsNullOrWhiteSpace(tabularMatch.Groups[2].Value) ? "UND" : tabularMatch.Groups[2].Value.ToUpperInvariant();
            var desc = CleanItemDescription(tabularMatch.Groups[3].Value);
            if (desc.Length >= 2 && !IsNonItemLine(desc))
            {
                var mathMatches = Math.Abs((qty1 * unitPrice1) - totalPrice1) <= 0.15m;
                item = new ReceiptItem
                {
                    Quantity = qty1,
                    Unit = unit,
                    Description = NormalizeProductOcrTypos(desc),
                    UnitPrice = unitPrice1,
                    TotalPrice = totalPrice1,
                    Confidence = mathMatches ? 0.95 : 0.82
                };
                return true;
            }
        }

        // Patrón 3: "1 MENU EJECUTIVO 18.00"
        var simpleQtyMatch = SimpleQtyDescriptionTotalRegex().Match(normalizedLine);
        if (simpleQtyMatch.Success &&
            TryParseDecimal(simpleQtyMatch.Groups[1].Value, out var qty3) &&
            TryParseDecimal(simpleQtyMatch.Groups[4].Value, out var amount3) &&
            qty3 > 0 && qty3 <= 500 && amount3 > 0)
        {
            var unit = string.IsNullOrWhiteSpace(simpleQtyMatch.Groups[2].Value) ? "UND" : simpleQtyMatch.Groups[2].Value.ToUpperInvariant();
            var desc = CleanItemDescription(simpleQtyMatch.Groups[3].Value);
            if (desc.Length >= 3 && desc.Any(char.IsLetter) && !IsNonItemLine(desc) && !IsHeaderNoiseLine(desc))
            {
                item = new ReceiptItem
                {
                    Quantity = qty3,
                    Unit = unit,
                    Description = NormalizeProductOcrTypos(desc),
                    UnitPrice = Math.Round(amount3 / qty3, 2),
                    TotalPrice = amount3,
                    Confidence = 0.88
                };
                return true;
            }
        }

        // Patrón 4: "DESCRIPCION [F10 | cant] [unitP] totalP"
        var descFirstMatch = DescriptionFirstItemRegex().Match(normalizedLine);
        if (descFirstMatch.Success &&
            TryParseDecimal(descFirstMatch.Groups[4].Value, out var totalPrice4) &&
            totalPrice4 > 0)
        {
            var desc = CleanItemDescription(descFirstMatch.Groups[1].Value);
            if (desc.Length >= 3 && desc.Any(char.IsLetter) && !IsNonItemLine(desc) && !IsHeaderNoiseLine(desc) && !IsSummaryOrFooterLine(desc))
            {
                var qtyToken = descFirstMatch.Groups[2].Value.Trim();
                decimal qty4 = 1m;
                string? unit4 = null;

                if (qtyToken.StartsWith('F') || qtyToken.StartsWith('f'))
                {
                    unit4 = NormalizeFractionToken(qtyToken);
                    qty4 = 1m;
                }
                else if (TryParseDecimal(qtyToken, out var parsedQty4) && parsedQty4 > 0 && parsedQty4 <= 500)
                {
                    qty4 = parsedQty4;
                }

                decimal unitPrice4 = descFirstMatch.Groups[3].Success &&
                                     TryParseDecimal(descFirstMatch.Groups[3].Value, out var explicitUnit4) &&
                                     explicitUnit4 > 0
                    ? explicitUnit4
                    : Math.Round(totalPrice4 / qty4, 2);

                item = new ReceiptItem
                {
                    Quantity = qty4,
                    Unit = unit4 ?? "UND",
                    Description = NormalizeProductOcrTypos(desc),
                    UnitPrice = unitPrice4,
                    TotalPrice = totalPrice4,
                    Confidence = 0.92
                };
                return true;
            }
        }

        // Patrón 4B: "DESCRIPCION totalP"
        var descPriceMatch = DescriptionWithTrailingPriceRegex().Match(normalizedLine);
        if (descPriceMatch.Success &&
            TryParseDecimal(descPriceMatch.Groups[2].Value, out var totalPrice4B) &&
            totalPrice4B > 0)
        {
            var rawDesc = descPriceMatch.Groups[1].Value.Trim();
            string? unit4B = null;
            rawDesc = TrailingFractionCodeRegex().Replace(rawDesc, m =>
            {
                unit4B ??= NormalizeFractionToken(m.Groups[1].Value);
                return " ";
            }).Trim();

            var desc4B = CleanItemDescription(rawDesc);
            if (desc4B.Length >= 3 &&
                desc4B.Count(char.IsLetter) >= 3 &&
                !IsNonItemLine(desc4B) &&
                !IsHeaderNoiseLine(desc4B) &&
                !IsSummaryOrFooterLine(desc4B) &&
                !ItemTableHeaderRegex().IsMatch(desc4B) &&
                !CustomerOrDocHeaderEndRegex().IsMatch(desc4B))
            {
                item = new ReceiptItem
                {
                    Quantity = 1m,
                    Unit = unit4B ?? "UND",
                    Description = NormalizeProductOcrTypos(desc4B),
                    UnitPrice = totalPrice4B,
                    TotalPrice = totalPrice4B,
                    Confidence = 0.88
                };
                return true;
            }
        }

        return false;
    }

    private static string TrimTrailingDecimalPunctuation(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return string.Empty;
        }

        return TrailingPriceNoisePunctuationRegex().Replace(line, "$1");
    }

    private static bool StartsLikeSpecOrDosageContinuation(string text)
    {
        return LeadingDosageOrPackagingRegex().IsMatch(text.TrimStart());
    }

    private static bool HasClosedItemTail(string description)
    {
        return ClosedItemPackagingTailRegex().IsMatch(description);
    }

    private static bool IsLikelyContinuationOfItem(string existingDescription, string candidateLine, int alreadyAppendedCount)
    {
        if (alreadyAppendedCount >= 2 || string.IsNullOrWhiteSpace(candidateLine))
        {
            return false;
        }

        var trimmed = candidateLine.Trim();

        // Si la línea candidata empieza claramente con presentación/empaque/laboratorio o continuación de caja/frasco, pertenece al ítem previo
        if (LeadingDosageOrPackagingRegex().IsMatch(trimmed))
        {
            return true;
        }

        // Si el ítem previo aún tiene una sola línea y la línea candidata es una continuación textual sin concentración nueva
        // tipo "5MG"/"200MG"/"3CC" (ej. nombre de laboratorio o segunda línea descriptiva "TOSTADO OSCURO ORGANICO"),
        // pertenece al mismo ítem.
        if (alreadyAppendedCount == 0 &&
            trimmed.Length <= 36 &&
            !ContainsProductDosagePatternRegex().IsMatch(trimmed) &&
            !trimmed.Contains("CAJX", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string StripTableHeaderTokens(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return string.Empty;
        }

        return InlineTableHeaderNoiseRegex().Replace(line, " ").Trim();
    }

    private static bool IsWrappedDescriptionContinuation(string line)
    {
        var trimmed = StripTableHeaderTokens(line.Trim());
        if (trimmed.Length < 3 ||
            IsSummaryOrFooterLine(trimmed) ||
            IsNonItemLine(trimmed) ||
            IsHeaderNoiseLine(trimmed) ||
            ItemTableHeaderRegex().IsMatch(trimmed) ||
            CustomerOrDocHeaderEndRegex().IsMatch(trimmed) ||
            StandaloneFractionCodeRegex().IsMatch(trimmed))
        {
            return false;
        }

        var normalized = NormalizeNoisyAmountSegment(trimmed);
        if (ExtractSingleAmountInLine(normalized, allowNoisyOcrDigits: true).HasValue ||
            MoneyAmountRegex().IsMatch(normalized) ||
            TabularItemWithUnitAndTotalRegex().IsMatch(normalized) ||
            SimpleQtyDescriptionTotalRegex().IsMatch(normalized) ||
            DescriptionFirstItemRegex().IsMatch(normalized))
        {
            return false;
        }

        return trimmed.Count(char.IsLetter) >= 2;
    }

    private static bool IsSummaryOrFooterLine(string line) =>
        SubtotalLineRegex().IsMatch(line) ||
        TaxLineRegex().IsMatch(line) ||
        TotalLineRegex().IsMatch(line) ||
        OtherChargesRegex().IsMatch(line) ||
        SonSpanishWordsRegex().IsMatch(line) ||
        PaymentLineRegex().IsMatch(line);

    private static string NormalizeFractionToken(string raw)
    {
        var upper = raw.Trim().ToUpperInvariant()
            .Replace(" ", string.Empty)
            .Replace('I', '1')
            .Replace('L', '1')
            .Replace('O', '0');
        return upper;
    }

    private static string NormalizeProductOcrTypos(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        // Corregir artefactos comunes de OCR en descripciones farmacéuticas (ej. "<00MG &1G" -> "500MG/8MG")
        var s = text.Replace("<00MG", "500MG", StringComparison.OrdinalIgnoreCase)
                    .Replace("&1G", "8MG", StringComparison.OrdinalIgnoreCase);
        return Regex.Replace(s, @"\s{2,}", " ").Trim();
    }

    private void EvaluateDoubtfulFields(ReceiptData receipt, ICountryReceiptProfile profile)
    {
        receipt.DoubtfulFields.Clear();
        var threshold = _options.ConfidenceThreshold;

        // Garantizar que ningún campo ausente o desconocido conserve una confianza artificial alta.
        if (receipt.DocumentType == ReceiptDocumentType.Unknown)
        {
            receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.0;
        }

        if (!receipt.Subtotal.HasValue)
        {
            receipt.FieldConfidences[ReceiptFieldNames.Subtotal] = 0.0;
        }

        if (!receipt.TaxAmount.HasValue)
        {
            receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = 0.0;
        }

        if (!receipt.Total.HasValue || receipt.Total.Value <= 0m)
        {
            receipt.FieldConfidences[ReceiptFieldNames.Total] = 0.0;
        }

        if (string.IsNullOrWhiteSpace(receipt.Currency))
        {
            receipt.FieldConfidences[ReceiptFieldNames.Currency] = 0.0;
        }

        string[] coreFields =
        [
            ReceiptFieldNames.DocumentType,
            ReceiptFieldNames.EmitterTaxId,
            ReceiptFieldNames.EmitterName,
            ReceiptFieldNames.SeriesAndNumber,
            ReceiptFieldNames.IssueDate,
            ReceiptFieldNames.Subtotal,
            ReceiptFieldNames.TaxAmount,
            ReceiptFieldNames.Total
        ];

        foreach (var field in coreFields)
        {
            var score = receipt.GetFieldConfidence(field);
            if (score < threshold)
            {
                receipt.DoubtfulFields.Add(field);
            }
        }

        if (receipt.DocumentType == ReceiptDocumentType.Unknown)
        {
            receipt.DoubtfulFields.Add(ReceiptFieldNames.DocumentType);
        }

        if (string.IsNullOrWhiteSpace(receipt.EmitterTaxId) || !profile.ValidateTaxId(receipt.EmitterTaxId, out _))
        {
            receipt.DoubtfulFields.Add(ReceiptFieldNames.EmitterTaxId);
        }

        if (string.IsNullOrWhiteSpace(receipt.SeriesAndNumber))
        {
            receipt.DoubtfulFields.Add(ReceiptFieldNames.SeriesAndNumber);
        }

        if (!receipt.IssueDate.HasValue)
        {
            receipt.DoubtfulFields.Add(ReceiptFieldNames.IssueDate);
        }

        if (!receipt.Total.HasValue || receipt.Total.Value <= 0m)
        {
            receipt.DoubtfulFields.Add(ReceiptFieldNames.Total);
        }

        if (string.IsNullOrWhiteSpace(receipt.Currency) ||
            receipt.GetFieldConfidence(ReceiptFieldNames.Currency) < threshold ||
            (!string.Equals(receipt.Currency, "PEN", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(receipt.Currency, "USD", StringComparison.OrdinalIgnoreCase)))
        {
            receipt.DoubtfulFields.Add(ReceiptFieldNames.Currency);
        }

        var scores = coreFields.Select(receipt.GetFieldConfidence).ToList();
        receipt.OverallConfidence = scores.Count > 0 ? Math.Round(scores.Average(), 2) : 0.0;
    }

    private static string StripRightSunatBoxFromLine(string line)
    {
        var match = RightColumnSunatTailRegex().Match(line);
        return match.Success ? line[..match.Index].Trim() : line;
    }

    private static bool IsCustomerOrBodyStartLine(string line) =>
        line.Contains("CLIENTE:", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("SEÑOR(ES)", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("SENOR(ES)", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("SEÑOR (ES)", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("SENOR (ES)", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("ADQUIRIENTE", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("DIRECCION:", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("DIRECCIÓN:", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrinterFooterLine(string line)
    {
        foreach (var kw in PrinterFooterNoiseKeywords)
        {
            if (line.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHeaderNoiseLine(string line)
    {
        foreach (var kw in IgnoredHeaderKeywords)
        {
            if (line.StartsWith(kw, StringComparison.OrdinalIgnoreCase) ||
                line.Equals(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (line.Contains("BOLETA", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("B0LETA", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("FACTURA", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("RECIBO POR HONORARIOS", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("RECIBO DE HONORARIOS", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("NOTA DE CR", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("R.U.C", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("RUC:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("RUC ", StringComparison.OrdinalIgnoreCase) ||
            line.Contains('@'))
        {
            return true;
        }

        return false;
    }

    private static bool IsNonItemLine(string line)
    {
        foreach (var kw in NonItemLineKeywords)
        {
            if (line.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExcludedSubtotalMatch(string line, Match subMatch)
    {
        var prefix = line[..subMatch.Index];
        var matched = subMatch.Value;
        var after = line[(subMatch.Index + subMatch.Length)..];

        if (line.Contains("EXONERAD", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("INAFECT", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("GRATUIT", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("NO GRAVAD", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("RETENCION", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("RETENCIÓN", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("PERCEPCION", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("PERCEPCIÓN", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("DESCUENTO", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("DSCTO", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("DCTO", StringComparison.OrdinalIgnoreCase))
        {
            // Permitir solo si la etiqueta explícita de subtotal aparece antes del concepto excluido en una fila multi-columna
            var excludedPos = NonSubtotalConceptRegex().Match(line);
            if (excludedPos.Success && excludedPos.Index <= subMatch.Index + subMatch.Length)
            {
                return true;
            }
        }

        // Evitar confundir "TOTAL NETO RECIBIDO" / "NETO A PAGAR" / "NETO A RECIBIR" / "IMPORTE NETO" con Subtotal
        if (matched.Contains("NETO", StringComparison.OrdinalIgnoreCase))
        {
            if (prefix.Contains("TOTAL", StringComparison.OrdinalIgnoreCase) ||
                prefix.Contains("IMPORTE", StringComparison.OrdinalIgnoreCase) ||
                after.TrimStart().StartsWith("RECIBID", StringComparison.OrdinalIgnoreCase) ||
                after.TrimStart().StartsWith("A PAGAR", StringComparison.OrdinalIgnoreCase) ||
                after.TrimStart().StartsWith("A RECIBIR", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExcludedTaxMatch(string line, Match taxMatch)
    {
        // Si la línea pertenece a retención, percepción, descuento u otros tributos,
        // excluir SOLO si el concepto excluido califica directamente al IGV (ej. "RETENCION IGV", "PERCEPCION DE IGV").
        // Si ya hubo un importe numérico o separación columnar entre ambos (ej. "DESCUENTO 0.00   IGV 18.00"),
        // el IGV corresponde a una columna/etiqueta independiente y debe reconocerse.
        var prefix = line[..taxMatch.Index];
        var nonTaxMatches = NonTaxConceptRegex().Matches(prefix);
        if (nonTaxMatches.Count == 0)
        {
            return false;
        }

        var lastExcluded = nonTaxMatches[^1];
        var between = prefix[(lastExcluded.Index + lastExcluded.Length)..];
        if (between.Contains('|') ||
            between.Contains('\t') ||
            between.Contains("  ", StringComparison.Ordinal) ||
            StrictAmountTokenCandidateRegex().IsMatch(NormalizeNoisyAmountSegment(between)))
        {
            return false;
        }

        return true;
    }

    private static bool IsExcludedTotalMatch(string line, Match totalMatch)
    {
        // Si la coincidencia es parte de "SUBTOTAL" / "SUB TOTAL" / "SUB-TOTAL", no es el Total final
        if (totalMatch.Index >= 3)
        {
            var prefix = line[..totalMatch.Index].TrimEnd('-', ' ', ':', '.');
            if (prefix.EndsWith("SUB", StringComparison.OrdinalIgnoreCase) ||
                TaxLineRegex().IsMatch(prefix) && TaxLineRegex().Matches(prefix)[^1] is Match lastTax &&
                (lastTax.Index + lastTax.Length) >= prefix.Length - 6)
            {
                return true;
            }
        }

        var afterText = line[totalMatch.Index..];
        return afterText.StartsWith("TOTAL ITEMS", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL ARTICULOS", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL CANT", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL PESO", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL DESCUENTO", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL DSCTO", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL RETENCION", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL RETENCIÓN", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL PERCEPCION", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL PERCEPCIÓN", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL IGV", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL I.G.V", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL TRIBUTOS", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL OP.", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL OP ", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL GRAVAD", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL EXONERAD", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL INAFECT", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL GRATUIT", StringComparison.OrdinalIgnoreCase) ||
               afterText.StartsWith("TOTAL VALOR VENTA", StringComparison.OrdinalIgnoreCase);
    }

    private static string SliceUntilNextSummaryLabel(string line, int startIndex, bool isTaxLabel = false)
    {
        if (startIndex < 0 || startIndex >= line.Length)
        {
            return string.Empty;
        }

        var tail = line[startIndex..];

        // En etiquetas compuestas como "IGV TOTAL: S/ 18.00", no cortar inmediatamente en "TOTAL".
        int searchOffset = 0;
        if (isTaxLabel)
        {
            var leadingTotalMatch = LeadingTaxTotalQualifierRegex().Match(tail);
            if (leadingTotalMatch.Success)
            {
                tail = " " + tail[leadingTotalMatch.Length..];
            }
        }

        var nextLabelMatch = NextSummaryKeywordRegex().Match(tail, searchOffset);
        return nextLabelMatch.Success ? tail[..nextLabelMatch.Index] : tail;
    }

    private static bool ExtractStrictAmountFromSegment(
        string segment,
        bool allowZero,
        bool isTaxSegment,
        out decimal? value,
        out string? invalidReason,
        out string? rawToken,
        out string? ambiguousRateWarning)
    {
        value = null;
        invalidReason = null;
        rawToken = null;
        ambiguousRateWarning = null;

        if (string.IsNullOrWhiteSpace(segment))
        {
            return false;
        }

        // Tratar un guion pegado directamente a la etiqueta ("IGV-18.00", "SUBTOTAL-100.00") como separador,
        // conservando el signo negativo cuando exista espacio, ':' o moneda previa ("IGV: -18.00", "IGV -18.00", "IGV S/ -18.00").
        var prepared = segment;
        if (prepared.Length > 1 && prepared[0] == '-' && prepared[1] != '-')
        {
            prepared = " " + prepared[1..];
        }

        var normalized = NormalizeNoisyAmountSegment(prepared);

        var validTokens = new List<(decimal Parsed, string Token, int MatchIndex, bool HasDecimals, bool HasCurrencyPrefix)>();

        // Detectar tokens numéricos completos (incluyendo signo negativo/positivo, decimales y agrupadores)
        // sin truncar más de dos decimales ni eliminar signos negativos reales.
        foreach (Match match in StrictAmountTokenCandidateRegex().Matches(normalized))
        {
            var token = match.Groups[1].Value;
            var endIdx = match.Index + match.Length;

            // Ignorar porcentajes explícitos (ej. "18%", "8%", "10%")
            if (endIdx < normalized.Length && normalized[endIdx] == '%')
            {
                continue;
            }

            // Ignorar notación científica o identificadores alfanuméricos pegados (ej. "1e3", "100abc")
            if (endIdx < normalized.Length && char.IsLetter(normalized[endIdx]))
            {
                rawToken ??= token + normalized[endIdx];
                invalidReason ??= "formato no numérico o científico";
                continue;
            }

            // Permitir retirar puntuación terminal ajena al importe únicamente cuando el resto es un importe inequívoco con 2 decimales (ej. "18.00.").
            var candidateToken = TrimSafeTerminalPunctuation(token, normalized, endIdx);

            if (TryParseStrictMonetaryAmount(candidateToken, allowZero, out var parsed, out var reason))
            {
                bool hasDec = candidateToken.Contains('.') || candidateToken.Contains(',');
                var beforeToken = normalized[..match.Index];
                bool hasCurr = TrailingCurrencyBeforeTokenRegex().IsMatch(beforeToken);

                // Evitar que un carácter OCR confundido con número entero antes de una palabra de etiqueta
                // (ej. "Total 8 pagur") se interprete como importe monetario, sin descartar importes enteros válidos
                // ("SUBTOTAL 100", "TOTAL S/ 50", "TOTAL 50 SOLES", "IGV 0").
                if (!hasDec && !hasCurr && IsFollowedByNonCurrencyWord(normalized, endIdx))
                {
                    continue;
                }

                validTokens.Add((parsed, candidateToken, match.Index, hasDec, hasCurr));

                if (!isTaxSegment)
                {
                    value = parsed;
                    invalidReason = null;
                    rawToken = candidateToken;
                    return true;
                }

                continue;
            }

            if (validTokens.Count == 0)
            {
                rawToken ??= token;
                invalidReason ??= reason;
                return false;
            }
        }

        if (validTokens.Count > 0)
        {
            // Para líneas de IGV con 2 tokens donde el primero es una tasa conocida (18 o 10) sin '%' ni símbolo monetario
            // y el segundo es un importe decimal (ej. "IGV 18   2.50" o "IGV (18) S/ 2.50"):
            if (isTaxSegment &&
                validTokens.Count >= 2 &&
                !validTokens[0].HasDecimals &&
                !validTokens[0].HasCurrencyPrefix &&
                (validTokens[0].Parsed == 18m || validTokens[0].Parsed == 10m) &&
                validTokens[1].HasDecimals)
            {
                var selected = validTokens[1];
                value = selected.Parsed;
                invalidReason = null;
                rawToken = selected.Token;

                if (!selected.HasCurrencyPrefix)
                {
                    ambiguousRateWarning = $"Posible confusión entre tasa tributaria y monto de IGV ('{validTokens[0].Token}' vs '{selected.Token}'); requiere revisión.";
                }

                return true;
            }

            var firstValid = validTokens[0];
            value = firstValid.Parsed;
            invalidReason = null;
            rawToken = firstValid.Token;
            return true;
        }

        // Si había un símbolo monetario seguido de texto no numérico real (ej. "S/ abc", "S/ NaN")
        var stripped = StripCurrencyAndSeparators(normalized);
        if (!string.IsNullOrWhiteSpace(stripped))
        {
            rawToken = stripped;
            invalidReason = "texto no numérico";
        }

        return false;
    }

    private static string TrimSafeTerminalPunctuation(string token, string normalized, int endIdx)
    {
        if (token.Length < 4)
        {
            return token;
        }

        char last = token[^1];
        if (last != '.' && last != ',')
        {
            return token;
        }

        // Solo recortar un único signo terminal si está al fin de palabra/línea y lo anterior termina en separador + 2 dígitos exactos.
        if (endIdx < normalized.Length && !char.IsWhiteSpace(normalized[endIdx]) && normalized[endIdx] != ')' && normalized[endIdx] != ';')
        {
            return token;
        }

        var trimmed = token[..^1];
        if (trimmed.Length >= 4 &&
            char.IsAsciiDigit(trimmed[^1]) &&
            char.IsAsciiDigit(trimmed[^2]) &&
            (trimmed[^3] == '.' || trimmed[^3] == ',') &&
            char.IsAsciiDigit(trimmed[^4]))
        {
            return trimmed;
        }

        return token;
    }

    private static string StripCurrencyAndSeparators(string text)
    {
        var s = CurrencyPrefixCleanupRegex().Replace(text, " ");
        s = LabelCurrencyQualifierCleanupRegex().Replace(s, " ");
        s = s.Trim(' ', ':', ';', '-', '=', '(', ')', '.');
        return s;
    }

    private static decimal? TryExtractAdjacentStandaloneAmount(
        IReadOnlyList<string> lines,
        int labelIndex,
        HashSet<int> consumedLines,
        bool allowZero,
        out string? invalidReason,
        out string? rawToken)
    {
        invalidReason = null;
        rawToken = null;

        // 1. Verificar la línea inmediatamente siguiente (si no está consumida ni es otra etiqueta de resumen)
        if (labelIndex + 1 < lines.Count &&
            !consumedLines.Contains(labelIndex + 1) &&
            !IsSummaryOrFooterLine(lines[labelIndex + 1]))
        {
            if (TryExtractStrictStandaloneLineAmount(lines[labelIndex + 1], allowZero, out var nextVal, out var nextReason, out var nextToken))
            {
                consumedLines.Add(labelIndex + 1);
                return nextVal;
            }

            if (nextReason is not null)
            {
                invalidReason = nextReason;
                rawToken = nextToken;
                return null;
            }
        }

        // 2. Verificar la línea inmediatamente anterior únicamente si la línea previa a esa no es otra etiqueta de resumen
        if (labelIndex - 1 >= 0 &&
            !consumedLines.Contains(labelIndex - 1) &&
            !IsSummaryOrFooterLine(lines[labelIndex - 1]) &&
            (labelIndex - 2 < 0 || !IsSummaryOrFooterLine(lines[labelIndex - 2])))
        {
            if (TryExtractStrictStandaloneLineAmount(lines[labelIndex - 1], allowZero, out var prevVal, out var prevReason, out var prevToken))
            {
                consumedLines.Add(labelIndex - 1);
                return prevVal;
            }

            if (prevReason is not null)
            {
                invalidReason = prevReason;
                rawToken = prevToken;
                return null;
            }
        }

        // 3. Verificar hasta 2 líneas después si la línea intermedia no es otra etiqueta de resumen
        if (labelIndex + 2 < lines.Count &&
            !consumedLines.Contains(labelIndex + 2) &&
            !IsSummaryOrFooterLine(lines[labelIndex + 1]) &&
            !IsSummaryOrFooterLine(lines[labelIndex + 2]))
        {
            if (TryExtractStrictStandaloneLineAmount(lines[labelIndex + 2], allowZero, out var next2Val, out var next2Reason, out var next2Token))
            {
                consumedLines.Add(labelIndex + 2);
                return next2Val;
            }

            if (next2Reason is not null)
            {
                invalidReason = next2Reason;
                rawToken = next2Token;
                return null;
            }
        }

        return null;
    }

    private static bool TryExtractStrictStandaloneLineAmount(
        string line,
        bool allowZero,
        out decimal? value,
        out string? invalidReason,
        out string? rawToken)
    {
        value = null;
        invalidReason = null;
        rawToken = null;

        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        // Proteger contra confusión con fechas, series-número o identificadores no monetarios cercanos a una etiqueta (REC29-REC32).
        if (DmyDateRegex().IsMatch(line) || IsoDateRegex().IsMatch(line) || HeaderSeriesNumberCheckRegex().IsMatch(line))
        {
            return false;
        }

        var trimmed = NormalizeNoisyAmountSegment(line.Trim());
        var match = StandaloneStrictCandidateLineRegex().Match(trimmed);
        if (!match.Success)
        {
            return false;
        }

        var token = TrimSafeTerminalPunctuation(match.Groups[1].Value, trimmed, match.Groups[1].Index + match.Groups[1].Length);

        // Un entero puro de >= 8 dígitos sin separador decimal ni moneda explícita corresponde habitualmente a RUC/DNI/correlativo, no a un importe.
        bool hasExplicitDecimal = token.Contains('.') || token.Contains(',');
        bool hasExplicitCurrency = CurrencyPrefixCleanupRegex().IsMatch(trimmed);
        if (!hasExplicitDecimal && !hasExplicitCurrency && token.Length >= 8)
        {
            return false;
        }

        if (TryParseStrictMonetaryAmount(token, allowZero, out var parsed, out var reason))
        {
            value = parsed;
            rawToken = token;
            return true;
        }

        rawToken = token;
        invalidReason = reason;
        return false;
    }

    private static string CleanCompanyName(string raw)
    {
        var cleaned = raw
            .TrimStart(' ', ':', '-', '*', '#', '.', '"', '\'')
            .TrimEnd(' ', ':', '-', '*', '#', '"', '\'');
        return Regex.Replace(cleaned, @"\s{2,}", " ");
    }

    private static string CleanItemDescription(string raw)
    {
        var cleaned = raw.Trim(' ', '-', '*', ':', '.', '|');
        return Regex.Replace(cleaned, @"\s{2,}", " ");
    }

    private static decimal? ExtractAmountAfterKeyword(string line, int startIndex, bool allowImplicitDotlessCents = false)
    {
        if (startIndex < 0 || startIndex >= line.Length)
        {
            return null;
        }

        // Cortar si más adelante en la misma fila aparece otra etiqueta (ej. "SUBTOTAL 100.00   IGV 18.00   TOTAL 118.00")
        var tail = line[startIndex..];
        var nextLabelMatch = NextSummaryKeywordRegex().Match(tail);
        var segment = nextLabelMatch.Success ? tail[..nextLabelMatch.Index] : tail;

        return ExtractFirstAmountInSegment(segment, allowNoisyOcrDigits: true, allowImplicitDotlessCents: allowImplicitDotlessCents);
    }

    private static decimal? ExtractFirstAmountInSegment(
        string segment,
        bool allowNoisyOcrDigits = false,
        bool allowImplicitDotlessCents = false)
    {
        var normalizedSegment = allowNoisyOcrDigits ? NormalizeNoisyAmountSegment(segment) : segment;
        foreach (Match match in MoneyAmountRegex().Matches(normalizedSegment))
        {
            var endIdx = match.Index + match.Length;
            if (endIdx < normalizedSegment.Length && normalizedSegment[endIdx] == '%')
            {
                continue;
            }

            if (TryParseDecimal(match.Groups[1].Value, out var value))
            {
                return value;
            }
        }

        if (allowImplicitDotlessCents)
        {
            var dotlessMatch = ImplicitCentsSummaryNumberRegex().Match(normalizedSegment);
            if (dotlessMatch.Success && int.TryParse(dotlessMatch.Groups[1].Value, out var rawCents) && rawCents >= 100 && rawCents <= 9999)
            {
                return Math.Round(rawCents / 100m, 2);
            }
        }

        return null;
    }

    private static decimal? ExtractLastAmountInLine(
        string line,
        bool allowNoisyOcrDigits = false,
        bool allowImplicitDotlessCents = false)
    {
        var normalizedLine = allowNoisyOcrDigits ? NormalizeNoisyAmountSegment(line) : line;
        var matches = MoneyAmountRegex().Matches(normalizedLine);
        if (matches.Count > 0)
        {
            for (var i = matches.Count - 1; i >= 0; i--)
            {
                var token = matches[i].Groups[1].Value;
                var endIdx = matches[i].Index + matches[i].Length;
                if (endIdx < normalizedLine.Length && normalizedLine[endIdx] == '%')
                {
                    continue;
                }

                if (TryParseDecimal(token, out var value))
                {
                    return value;
                }
            }
        }

        if (allowImplicitDotlessCents)
        {
            var dotlessMatch = ImplicitCentsSummaryNumberRegex().Match(normalizedLine);
            if (dotlessMatch.Success && int.TryParse(dotlessMatch.Groups[1].Value, out var rawCents) && rawCents >= 100 && rawCents <= 9999)
            {
                return Math.Round(rawCents / 100m, 2);
            }
        }

        return null;
    }

    private static decimal? ExtractSingleAmountInLine(
        string line,
        bool allowNoisyOcrDigits = false,
        bool allowImplicitDotlessCents = false)
    {
        var trimmed = allowNoisyOcrDigits ? NormalizeNoisyAmountSegment(line.Trim()) : line.Trim();
        var match = StandaloneMoneyLineRegex().Match(trimmed);
        if (match.Success && TryParseDecimal(match.Groups[1].Value, out var val))
        {
            return val;
        }

        if (allowImplicitDotlessCents)
        {
            var dotlessMatch = StandaloneImplicitCentsLineRegex().Match(trimmed);
            if (dotlessMatch.Success && int.TryParse(dotlessMatch.Groups[1].Value, out var rawCents) && rawCents >= 100 && rawCents <= 9999)
            {
                return Math.Round(rawCents / 100m, 2);
            }
        }

        return null;
    }

    private static string NormalizeNoisyAmountSegment(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        // Normalizar símbolos de moneda mal leídos por OCR ("SI.", "S1.", "5/.") a "S/. "
        var s = NoisySolesSymbolRegex().Replace(text, "S/. ");

        // REG-OCR-01: Separar símbolos o códigos monetarios legítimos pegados al dígito ("S/.18.00", "S/18.00", "PEN18.00", "USD18.00", "US$18.00")
        // evitando que el punto de "S/." se confunda con separador decimal (".18").
        s = GluedCurrencySymbolPrefixRegex().Replace(s, "$1 ");
        s = GluedCurrencyCodePrefixRegex().Replace(s, "$1 ");

        // REG-OCR-03: Normalización estrictamente contextual de O/o -> 0 únicamente en estructuras decimales inequívocas con dígitos reales
        // (ej. "18.0O" -> "18.00", "18.OO" -> "18.00", "1O.00" -> "10.00"), sin alterar texto ambiguo ("O.OO", "OOO", "18O").
        s = ContextualDecimalTailLetterZeroRegex().Replace(s, m =>
            m.Groups[1].Value + m.Groups[2].Value.Replace('O', '0').Replace('o', '0'));
        s = ContextualIntPartLetterZeroRegex().Replace(s, m =>
            m.Groups[1].Value.Replace('O', '0').Replace('o', '0') + m.Groups[2].Value);

        // Reemplazar "1.xx" mal leído con I/l/|/! al inicio (ej. "I37", "I 37", "I3?" -> "1.37")
        s = NoisyLeadingOneCentsRegex().Replace(s, m =>
        {
            var d1 = m.Groups[1].Value;
            var d2 = m.Groups[2].Value == "?" ? "7" : m.Groups[2].Value;
            return $"1.{d1}{d2}";
        });

        // Reemplazar "0.00" mal leído como "U 00", "O 00" (sin incluir ')' para no corromper "(PEN) 00.00")
        s = NoisyZeroAmountRegex().Replace(s, "0.00");

        // Reemplazar apóstrofes/comas seguidos de O/0 (ej. "200' O", "200, o" -> "200.00")
        s = NoisyDecimalTailRegex().Replace(s, m => $"{m.Groups[1].Value}.00");

        // Quitar espacios accidentales alrededor del punto o coma decimal (ej. "1,200. 00" -> "1,200.00")
        s = SpacedDecimalSeparatorRegex().Replace(s, "$1$2$3");

        // Reconstruir puntos decimales borrados por filtros de escaneo en montos con centavos separados por espacio (ej. "9 00" -> "9.00", "7 63" -> "7.63", "1 37" -> "1.37")
        s = SpacedCentsAmountRegex().Replace(s, "$1.$2");

        return s;
    }

    private static decimal? TryExtractPaymentLineAmount(IReadOnlyList<string> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var match = PaymentLineRegex().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var amount = ExtractAmountAfterKeyword(line, match.Index + match.Length)
                ?? (i + 1 < lines.Count ? ExtractSingleAmountInLine(lines[i + 1], allowNoisyOcrDigits: true) : null)
                ?? (i - 1 >= 0 ? ExtractSingleAmountInLine(lines[i - 1], allowNoisyOcrDigits: true) : null);

            if (amount is > 0)
            {
                return amount;
            }
        }

        return null;
    }

    private static decimal? TryExtractAmountFromSpanishWords(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            var match = SonSpanishWordsRegex().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var wordsPart = match.Groups[1].Value.ToUpperInvariant();
            var centsRaw = match.Groups[2].Success ? match.Groups[2].Value : (match.Groups[3].Success ? match.Groups[3].Value : "0");
            centsRaw = centsRaw.Replace('O', '0').Replace('o', '0');
            var centsPart = int.TryParse(centsRaw, out var c) ? c : 0;

            var integerAmount = ParseSpanishNumberWords(wordsPart);
            if (integerAmount > 0)
            {
                return integerAmount + (centsPart / 100m);
            }
        }

        return null;
    }

    private static decimal ParseSpanishNumberWords(string text)
    {
        var tokens = Regex.Split(text, @"[\s\-]+")
            .Where(t => !string.IsNullOrWhiteSpace(t) && !t.Equals("Y", StringComparison.OrdinalIgnoreCase) && !t.Equals("CON", StringComparison.OrdinalIgnoreCase))
            .ToList();

        decimal total = 0m;
        decimal current = 0m;

        foreach (var token in tokens)
        {
            switch (token)
            {
                case "UN" or "UNO" or "UNA": current += 1; break;
                case "DOS": current += 2; break;
                case "TRES": current += 3; break;
                case "CUATRO": current += 4; break;
                case "CINCO": current += 5; break;
                case "SEIS": current += 6; break;
                case "SIETE": current += 7; break;
                case "OCHO": current += 8; break;
                case "NUEVE" or "EVE" or "NUFVE": current += 9; break;
                case "DIEZ": current += 10; break;
                case "ONCE": current += 11; break;
                case "DOCE": current += 12; break;
                case "TRECE": current += 13; break;
                case "CATORCE": current += 14; break;
                case "QUINCE": current += 15; break;
                case "DIECISEIS" or "DIECISÉIS": current += 16; break;
                case "DIECISIETE": current += 17; break;
                case "DIECIOCHO": current += 18; break;
                case "DIECINUEVE": current += 19; break;
                case "VEINTE": current += 20; break;
                case "VEINTIUN" or "VEINTIUNO": current += 21; break;
                case "VEINTIDOS" or "VEINTIDÓS": current += 22; break;
                case "VEINTITRES" or "VEINTITRÉS": current += 23; break;
                case "VEINTICUATRO": current += 24; break;
                case "VEINTICINCO": current += 25; break;
                case "VEINTISEIS" or "VEINTISÉIS": current += 26; break;
                case "VEINTISIETE": current += 27; break;
                case "VEINTIOCHO": current += 28; break;
                case "VEINTINUEVE": current += 29; break;
                case "TREINTA": current += 30; break;
                case "CUARENTA": current += 40; break;
                case "CINCUENTA": current += 50; break;
                case "SESENTA": current += 60; break;
                case "SETENTA": current += 70; break;
                case "OCHENTA": current += 80; break;
                case "NOVENTA": current += 90; break;
                case "CIEN" or "CIENTO": current += 100; break;
                case "DOSCIENTOS" or "DOSCIENTAS": current += 200; break;
                case "TRESCIENTOS" or "TRESCIENTAS": current += 300; break;
                case "CUATROCIENTOS" or "CUATROCIENTAS": current += 400; break;
                case "QUINIENTOS" or "QUINIENTAS": current += 500; break;
                case "SEISCIENTOS" or "SEISCIENTAS": current += 600; break;
                case "SETECIENTOS" or "SETECIENTAS": current += 700; break;
                case "OCHOCIENTOS" or "OCHOCIENTAS": current += 800; break;
                case "NOVECIENTOS" or "NOVECIENTAS": current += 900; break;
                case "MIL":
                    total += (current == 0 ? 1 : current) * 1000;
                    current = 0;
                    break;
            }
        }

        return total + current;
    }

    private static bool IsValidAuthorizedAmount(decimal value, bool allowZero)
    {
        if (allowZero ? value < 0m : value <= 0m)
        {
            return false;
        }

        if (value > MaxAuthorizedAmount)
        {
            return false;
        }

        return decimal.Round(value, 2, MidpointRounding.AwayFromZero) == value;
    }

    private static bool TryParseStrictMonetaryAmount(
        string? raw,
        bool allowZero,
        out decimal result,
        out string? failureReason)
    {
        result = 0m;
        failureReason = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            failureReason = "vacío";
            return false;
        }

        var cleaned = raw.Trim();
        if (cleaned.StartsWith('-'))
        {
            failureReason = "importe negativo";
            return false;
        }

        if (cleaned.StartsWith('+'))
        {
            failureReason = "signo positivo no permitido";
            return false;
        }

        foreach (var ch in cleaned)
        {
            if (!char.IsAsciiDigit(ch) && ch != '.' && ch != ',')
            {
                failureReason = "caracteres no numéricos";
                return false;
            }
        }

        int dotCount = cleaned.Count(c => c == '.');
        int commaCount = cleaned.Count(c => c == ',');
        string normalized;

        if (dotCount == 0 && commaCount == 0)
        {
            normalized = cleaned;
        }
        else if (dotCount > 0 && commaCount > 0)
        {
            int lastDot = cleaned.LastIndexOf('.');
            int lastComma = cleaned.LastIndexOf(',');

            if (lastDot > lastComma)
            {
                if (dotCount != 1)
                {
                    failureReason = "agrupación de miles inválida";
                    return false;
                }

                var intPart = cleaned[..lastDot];
                var decPart = cleaned[(lastDot + 1)..];
                if (!CommaThousandsRegex().IsMatch(intPart) || !OneOrTwoDigitsRegex().IsMatch(decPart))
                {
                    failureReason = decPart.Length > 2 ? "más de dos decimales" : "agrupación de miles inválida";
                    return false;
                }

                normalized = intPart.Replace(",", string.Empty) + "." + decPart;
            }
            else
            {
                if (commaCount != 1)
                {
                    failureReason = "agrupación de miles inválida";
                    return false;
                }

                var intPart = cleaned[..lastComma];
                var decPart = cleaned[(lastComma + 1)..];
                if (!DotThousandsRegex().IsMatch(intPart) || !OneOrTwoDigitsRegex().IsMatch(decPart))
                {
                    failureReason = decPart.Length > 2 ? "más de dos decimales" : "agrupación de miles inválida";
                    return false;
                }

                normalized = intPart.Replace(".", string.Empty) + "." + decPart;
            }
        }
        else if (dotCount > 0)
        {
            if (dotCount == 1)
            {
                int pos = cleaned.IndexOf('.');
                var intPart = cleaned[..pos];
                var decPart = cleaned[(pos + 1)..];
                if (intPart.Length == 0 || decPart.Length == 0)
                {
                    failureReason = "formato decimal incompleto";
                    return false;
                }

                if (decPart.Length is 1 or 2)
                {
                    normalized = intPart + "." + decPart;
                }
                else if (decPart.Length == 3 && intPart.Length <= 3)
                {
                    failureReason = "formato ambiguo (separador único con tres dígitos)";
                    return false;
                }
                else
                {
                    failureReason = "más de dos decimales";
                    return false;
                }
            }
            else
            {
                if (!DotThousandsRegex().IsMatch(cleaned))
                {
                    failureReason = "agrupación de miles inválida";
                    return false;
                }

                normalized = cleaned.Replace(".", string.Empty);
            }
        }
        else
        {
            if (commaCount == 1)
            {
                int pos = cleaned.IndexOf(',');
                var intPart = cleaned[..pos];
                var decPart = cleaned[(pos + 1)..];
                if (intPart.Length == 0 || decPart.Length == 0)
                {
                    failureReason = "formato decimal incompleto";
                    return false;
                }

                if (decPart.Length is 1 or 2)
                {
                    normalized = intPart + "." + decPart;
                }
                else if (decPart.Length == 3 && intPart.Length <= 3)
                {
                    failureReason = "formato ambiguo (separador único con tres dígitos)";
                    return false;
                }
                else
                {
                    failureReason = "más de dos decimales";
                    return false;
                }
            }
            else
            {
                if (!CommaThousandsRegex().IsMatch(cleaned))
                {
                    failureReason = "agrupación de miles inválida";
                    return false;
                }

                normalized = cleaned.Replace(",", string.Empty);
            }
        }

        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed))
        {
            failureReason = "excede el límite máximo autorizado de 999,999,999.99";
            return false;
        }

        if (parsed < 0m)
        {
            failureReason = "importe negativo";
            return false;
        }

        if (!allowZero && parsed == 0m)
        {
            failureReason = "importe igual a cero";
            return false;
        }

        if (parsed > MaxAuthorizedAmount)
        {
            failureReason = "excede el límite máximo autorizado de 999,999,999.99";
            return false;
        }

        if (decimal.Round(parsed, 2, MidpointRounding.AwayFromZero) != parsed)
        {
            failureReason = "más de dos decimales";
            return false;
        }

        result = parsed;
        return true;
    }

    private static bool TryParseDecimal(string raw, out decimal result)
    {
        return TryParseStrictMonetaryAmount(raw, allowZero: true, out result, out _);
    }

    private static bool IsQrOrUrlPayloadLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var trimmed = line.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Cadena pipe-delimited candidata a QR (al menos 3 separadores '|')
        int pipeCount = 0;
        foreach (var ch in trimmed)
        {
            if (ch == '|')
            {
                pipeCount++;
                if (pipeCount >= 3)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void TryApplySunatQrPipeSummary(
        string fullText,
        ICountryReceiptProfile profile,
        ReceiptData receipt)
    {
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return;
        }

        // Política QR SUNAT (R.S. N.° 097-2012/SUNAT, R.S. N.° 117-2017/SUNAT, R.S. N.° 340-2017/SUNAT y R.S. N.° 309-2018/SUNAT):
        // Formato oficial pipe-delimited:
        // RUC(0)|TIPO_DOC(1)|SERIE(2)|NUMERO(3)|MTO_TOTAL_IGV(4)|MTO_TOTAL_COMPROBANTE(5)|FECHA_EMISION(6)|TIPO_DOC_ADQ(7)|NUM_DOC_ADQ(8)|VALOR_RESUMEN(9)
        // Restricciones estrictas:
        // - No interpreta URLs ni QR de formato desconocido.
        // - No fabrica Subtotal (el formato QR SUNAT no contiene campo de subtotal).
        // - No inventa moneda (el formato QR SUNAT estándar no incluye campo de moneda).
        // - No combina importes si la identidad documental (RUC o Serie-Correlativo) difiere del texto OCR.
        // - No sobrescribe silenciosamente contradicciones entre OCR y QR ni limpia advertencias previas.
        var rawLines = fullText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var rawLine in rawLines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 ||
                trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!trimmed.Contains('|'))
            {
                continue;
            }

            // Extraer el segmento pipe-delimited si viniera precedido por texto (ej. "QR: 20100070970|...")
            var candidateLine = trimmed;
            var qrPrefixMatch = QrLabelPrefixRegex().Match(candidateLine);
            if (qrPrefixMatch.Success)
            {
                candidateLine = candidateLine[(qrPrefixMatch.Index + qrPrefixMatch.Length)..].Trim();
            }

            var fields = candidateLine.Split('|');
            if (fields.Length < 4)
            {
                continue;
            }

            var rucRaw = fields[0].Trim();
            var docTypeCode = fields[1].Trim();
            bool looksLikeSunatCandidate =
                ElevenDigitsRegex().IsMatch(rucRaw) &&
                TwoDigitsRegex().IsMatch(docTypeCode);

            if (!looksLikeSunatCandidate)
            {
                // Formato pipe no identificado como SUNAT: ignorar sin usarlo como evidencia tributaria.
                continue;
            }

            // Validar estructura mínima oficial SUNAT: requiere al menos 7 segmentos (campos 0..6: RUC..FECHA)
            if (fields.Length < 7)
            {
                AddWarningOnce(receipt, "Se detectó un código QR SUNAT incompleto; sus campos no fueron utilizados como evidencia tributaria.");
                return;
            }

            // 1. Validar RUC (Módulo 11)
            if (!profile.ValidateTaxId(rucRaw, out var qrRuc))
            {
                AddWarningOnce(receipt, "El RUC del código QR SUNAT es inválido; el QR fue descartado.");
                return;
            }

            // 2. Validar código de tipo documental (SUNAT Catálogo N.° 01)
            if (docTypeCode is not ("01" or "02" or "03" or "07" or "08"))
            {
                AddWarningOnce(receipt, $"El tipo de comprobante '{docTypeCode}' en el código QR SUNAT no está soportado; el QR fue descartado.");
                return;
            }

            var qrDocType = docTypeCode switch
            {
                "01" => ReceiptDocumentType.Factura,
                "02" => ReceiptDocumentType.ReciboPorHonorarios,
                "03" => ReceiptDocumentType.Boleta,
                "07" => ReceiptDocumentType.NotaDeCredito,
                _ => ReceiptDocumentType.Unknown
            };

            // 3. Validar Serie y Correlativo
            var qrSeries = fields[2].Trim().ToUpperInvariant();
            var qrCorrelative = fields[3].Trim();
            if (!SunatQrSeriesRegex().IsMatch(qrSeries) || !SunatQrCorrelativeRegex().IsMatch(qrCorrelative))
            {
                AddWarningOnce(receipt, "La serie o correlativo del código QR SUNAT tiene formato inválido; el QR fue descartado.");
                return;
            }

            // 4. Validar Fecha (si está presente en campo 6)
            DateTime? qrDate = null;
            var dateRaw = fields[6].Trim();
            if (!string.IsNullOrWhiteSpace(dateRaw) && dateRaw != "-")
            {
                qrDate = TryParseDateFromText(dateRaw, out _);
                if (!qrDate.HasValue)
                {
                    AddWarningOnce(receipt, $"La fecha '{dateRaw}' del código QR SUNAT es inválida; el QR fue descartado.");
                    return;
                }
            }

            // 5. Validar Importe Total (campo 5, obligatorio y estricto)
            var totalRaw = fields[5].Trim();
            if (!TryParseStrictMonetaryAmount(totalRaw, allowZero: false, out var qrTotal, out var totalError))
            {
                receipt.FieldConfidences[ReceiptFieldNames.Total] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.Total), 0.50);
                AddWarningOnce(receipt, $"El importe Total en el código QR SUNAT fue rechazado ('{totalRaw}': {totalError}).");
                return;
            }

            // 6. Validar Importe IGV (campo 4, opcional: puede venir vacío o '-' si ausente; si presente, debe ser estrictamente válido)
            decimal? qrIgv = null;
            var igvRaw = fields[4].Trim();
            if (!string.IsNullOrWhiteSpace(igvRaw) && igvRaw != "-")
            {
                if (!TryParseStrictMonetaryAmount(igvRaw, allowZero: true, out var parsedIgv, out var igvError))
                {
                    receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount), 0.50);
                    AddWarningOnce(receipt, $"El importe de {profile.TaxLabel} en el código QR SUNAT fue rechazado ('{igvRaw}': {igvError}).");
                    return;
                }

                qrIgv = parsedIgv;
            }

            // 7. Verificar etiqueta explícita opcional de moneda solo si algún campo adicional etiquetado la declara (ej. "MONEDA=USD")
            // Nunca inferir moneda desde una posición no estandarizada.
            string? qrExplicitCurrency = null;
            for (var extraIdx = 7; extraIdx < fields.Length; extraIdx++)
            {
                var extraMatch = ExplicitQrCurrencyTagRegex().Match(fields[extraIdx].Trim());
                if (extraMatch.Success)
                {
                    qrExplicitCurrency = extraMatch.Groups[1].Value.Trim().ToUpperInvariant();
                    break;
                }
            }

            // 8. Verificación de concordancia de identidad documental entre texto OCR y QR
            string? existingValidRuc = null;
            bool ocrHasValidRuc = !string.IsNullOrWhiteSpace(receipt.EmitterTaxId) &&
                                  profile.ValidateTaxId(receipt.EmitterTaxId, out existingValidRuc);
            bool ocrHasSeries = !string.IsNullOrWhiteSpace(receipt.Series);
            bool ocrHasCorrelative = !string.IsNullOrWhiteSpace(receipt.CorrelativeNumber);

            bool rucConflict = ocrHasValidRuc &&
                               !string.Equals(existingValidRuc, qrRuc, StringComparison.Ordinal);

            bool seriesConflict = ocrHasSeries &&
                                  !string.Equals(receipt.Series, qrSeries, StringComparison.OrdinalIgnoreCase);

            bool correlativeConflict = ocrHasCorrelative &&
                                       !string.Equals(
                                           NormalizeCorrelativeForComparison(receipt.CorrelativeNumber!),
                                           NormalizeCorrelativeForComparison(qrCorrelative),
                                           StringComparison.Ordinal);

            if (rucConflict || seriesConflict || correlativeConflict)
            {
                receipt.FieldConfidences[ReceiptFieldNames.EmitterTaxId] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.EmitterTaxId), 0.50);
                receipt.FieldConfidences[ReceiptFieldNames.SeriesAndNumber] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.SeriesAndNumber), 0.50);
                if (receipt.Total.HasValue)
                {
                    receipt.FieldConfidences[ReceiptFieldNames.Total] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.Total), 0.55);
                }

                if (receipt.TaxAmount.HasValue)
                {
                    receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount), 0.55);
                }

                var detallesIdentidad = new List<string>();
                if (rucConflict) detallesIdentidad.Add($"RUC OCR ({existingValidRuc}) vs QR ({qrRuc})");
                if (seriesConflict) detallesIdentidad.Add($"Serie OCR ({receipt.Series}) vs QR ({qrSeries})");
                if (correlativeConflict) detallesIdentidad.Add($"Número OCR ({receipt.CorrelativeNumber}) vs QR ({qrCorrelative})");

                AddWarningOnce(receipt, $"Conflicto de identidad documental entre texto OCR y código QR SUNAT ({string.Join("; ", detallesIdentidad)}); no se combinaron sus importes.");
                return;
            }

            // Verificar identidad insuficiente (QR-R14): si el OCR no aportó ni RUC válido ni Serie-Correlativo
            // y existen discrepancias de importes/fecha/tipo respecto al QR, no fusionar fuentes cuya correspondencia no está confirmada.
            bool ocrHasAnyIdentity = ocrHasValidRuc || (ocrHasSeries && ocrHasCorrelative);
            bool preTotalMismatch = receipt.Total.HasValue && receipt.Total.Value != qrTotal;
            bool preIgvMismatch = receipt.TaxAmount.HasValue && qrIgv.HasValue && receipt.TaxAmount.Value != qrIgv.Value;
            bool preDateMismatch = receipt.IssueDate.HasValue && qrDate.HasValue && receipt.IssueDate.Value.Date != qrDate.Value.Date;
            bool preDocMismatch = receipt.DocumentType != ReceiptDocumentType.Unknown && qrDocType != ReceiptDocumentType.Unknown && receipt.DocumentType != qrDocType;

            if (!ocrHasAnyIdentity && (preTotalMismatch || preIgvMismatch || preDateMismatch || preDocMismatch))
            {
                if (receipt.Total.HasValue) receipt.FieldConfidences[ReceiptFieldNames.Total] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.Total), 0.50);
                if (receipt.TaxAmount.HasValue) receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount), 0.50);
                if (receipt.IssueDate.HasValue) receipt.FieldConfidences[ReceiptFieldNames.IssueDate] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.IssueDate), 0.50);
                if (receipt.DocumentType != ReceiptDocumentType.Unknown) receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.DocumentType), 0.50);

                AddWarningOnce(receipt, "Identidad insuficiente para confirmar correspondencia entre texto OCR y código QR SUNAT; no se combinaron sus importes; requiere revisión.");
                return;
            }

            // 9. Fusión determinista de identidad y fecha (completar solo si ausente; advertir si contradice)
            if (string.IsNullOrWhiteSpace(receipt.EmitterTaxId) || !profile.ValidateTaxId(receipt.EmitterTaxId, out _))
            {
                receipt.EmitterTaxId = qrRuc;
                receipt.FieldConfidences[ReceiptFieldNames.EmitterTaxId] = 0.95;
                receipt.ValidationWarnings.RemoveAll(w => w.Contains("dígito verificador", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                receipt.FieldConfidences[ReceiptFieldNames.EmitterTaxId] = Math.Max(receipt.GetFieldConfidence(ReceiptFieldNames.EmitterTaxId), 0.96);
            }

            if (string.IsNullOrWhiteSpace(receipt.SeriesAndNumber))
            {
                receipt.Series = qrSeries;
                receipt.CorrelativeNumber = qrCorrelative;
                receipt.SeriesAndNumber = $"{qrSeries}-{qrCorrelative}";
                receipt.FieldConfidences[ReceiptFieldNames.SeriesAndNumber] = 0.95;
            }
            else
            {
                receipt.FieldConfidences[ReceiptFieldNames.SeriesAndNumber] = Math.Max(receipt.GetFieldConfidence(ReceiptFieldNames.SeriesAndNumber), 0.96);
            }

            if (qrDate.HasValue)
            {
                if (!receipt.IssueDate.HasValue)
                {
                    receipt.IssueDate = qrDate.Value;
                    receipt.FieldConfidences[ReceiptFieldNames.IssueDate] = 0.94;
                }
                else if (receipt.IssueDate.Value.Date != qrDate.Value.Date)
                {
                    receipt.FieldConfidences[ReceiptFieldNames.IssueDate] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.IssueDate), 0.50);
                    AddWarningOnce(receipt, $"Contradicción en fecha de emisión: texto OCR ({receipt.IssueDate.Value:yyyy-MM-dd}) vs código QR ({qrDate.Value:yyyy-MM-dd}); requiere revisión.");
                }
            }

            // 10. Fusión de tipo documental (sin ocultar contradicciones)
            if (qrDocType != ReceiptDocumentType.Unknown)
            {
                if (receipt.DocumentType == ReceiptDocumentType.Unknown)
                {
                    receipt.DocumentType = qrDocType;
                    receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.94;
                }
                else if (receipt.DocumentType == qrDocType)
                {
                    receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = Math.Max(receipt.GetFieldConfidence(ReceiptFieldNames.DocumentType), 0.96);
                }
                else
                {
                    receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.45;
                    AddWarningOnce(receipt, $"Contradicción de tipo documental: texto OCR ({receipt.DocumentType}) vs código QR ({qrDocType}); requiere revisión.");
                }
            }

            // 11. Fusión de moneda explícita (solo si el QR incluyó etiqueta explícita de moneda)
            if (!string.IsNullOrWhiteSpace(qrExplicitCurrency))
            {
                if (string.IsNullOrWhiteSpace(receipt.Currency))
                {
                    receipt.Currency = qrExplicitCurrency;
                    receipt.CurrencySymbol = qrExplicitCurrency == "USD" ? "US$" : (qrExplicitCurrency == "PEN" ? "S/" : qrExplicitCurrency);
                    receipt.FieldConfidences[ReceiptFieldNames.Currency] = 0.92;
                }
                else if (!string.Equals(receipt.Currency, qrExplicitCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    receipt.FieldConfidences[ReceiptFieldNames.Currency] = 0.45;
                    AddWarningOnce(receipt, $"Contradicción de moneda: texto OCR ({receipt.Currency}) vs código QR ({qrExplicitCurrency}); requiere revisión.");
                }
            }

            // 12. Fusión de Total e IGV — NUNCA fabricar Subtotal ni mezclar IGV de un QR cuyo Total contradice al OCR (REG-OCR-07).
            bool totalConflict = false;
            bool amountConflict = false;
            if (!receipt.Total.HasValue)
            {
                receipt.Total = qrTotal;
                receipt.FieldConfidences[ReceiptFieldNames.Total] = 0.95;
            }
            else if (receipt.Total.Value == qrTotal)
            {
                receipt.FieldConfidences[ReceiptFieldNames.Total] = Math.Max(receipt.GetFieldConfidence(ReceiptFieldNames.Total), 0.96);
            }
            else
            {
                totalConflict = true;
                amountConflict = true;
                receipt.FieldConfidences[ReceiptFieldNames.Total] = 0.45;
                AddWarningOnce(receipt, $"Contradicción en Importe Total: texto OCR ({receipt.Total.Value:0.00}) vs código QR ({qrTotal:0.00}); requiere revisión.");
            }

            if (qrIgv.HasValue)
            {
                if (qrIgv.Value > 0m && qrIgv.Value >= qrTotal)
                {
                    amountConflict = true;
                    receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = 0.45;
                    AddWarningOnce(receipt, $"El {profile.TaxLabel} del código QR ({qrIgv.Value:0.00}) es igual o superior al Total del QR ({qrTotal:0.00}).");
                }
                else if (totalConflict)
                {
                    // REG-OCR-07: Ante contradicción en Total entre OCR y QR, JAMÁS adoptar silenciosamente el IGV del QR
                    // ni elevar confianza de un IGV OCR existente; los importes de fuentes contradictorias no se mezclan.
                    amountConflict = true;
                    if (!receipt.TaxAmount.HasValue)
                    {
                        AddWarningOnce(receipt, $"Contradicción en Importe Total impidió adoptar el {profile.TaxLabel} del código QR ({qrIgv.Value:0.00}); requiere revisión.");
                    }
                    else if (receipt.TaxAmount.Value != qrIgv.Value)
                    {
                        receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = 0.45;
                        AddWarningOnce(receipt, $"Contradicción en {profile.TaxLabel}: texto OCR ({receipt.TaxAmount.Value:0.00}) vs código QR ({qrIgv.Value:0.00}); requiere revisión.");
                    }
                    else
                    {
                        receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = Math.Min(receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount), 0.50);
                    }
                }
                else if (!receipt.TaxAmount.HasValue)
                {
                    receipt.TaxAmount = qrIgv.Value;
                    receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = 0.95;
                }
                else if (receipt.TaxAmount.Value == qrIgv.Value)
                {
                    receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = Math.Max(receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount), 0.96);
                }
                else
                {
                    amountConflict = true;
                    receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = 0.45;
                    AddWarningOnce(receipt, $"Contradicción en {profile.TaxLabel}: texto OCR ({receipt.TaxAmount.Value:0.00}) vs código QR ({qrIgv.Value:0.00}); requiere revisión.");
                }
            }

            // 13. Revalidar coherencia financiera sin mutar ningún importe ni limpiar advertencias
            ValidateFinancialCoherenceWithoutMutation(fullText, profile, receipt, amountConflict);
            return;
        }
    }

    private static string NormalizeCorrelativeForComparison(string correlative)
    {
        var trimmed = correlative.Trim().TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    /// <summary>
    /// Reconstruye la disposición espacial 2D del comprobante empleando las coordenadas <see cref="OcrBoundingBox"/>
    /// de las líneas y palabras reconocidas por el motor OCR, o recurre al formateador espacial heurístico si no hay coordenadas.
    /// </summary>
    public static string BuildSpatialTextFromOcrResult(OcrResult? ocrResult, string? fallbackRawText = null)
    {
        if (ocrResult is null)
        {
            return BuildSpatialTextFromRawText(fallbackRawText);
        }

        var linesWithBox = ocrResult.Lines
            .Where(l => !string.IsNullOrWhiteSpace(l.Text) && l.BoundingBox.Width > 0 && l.BoundingBox.Height > 0)
            .ToList();

        if (linesWithBox.Count == 0)
        {
            return BuildSpatialTextFromRawText(!string.IsNullOrWhiteSpace(ocrResult.Text) ? ocrResult.Text : fallbackRawText);
        }

        // Separar por páginas si hay saltos negativos grandes en Y (documentos multipágina consolidados)
        var pages = new List<List<OcrLine>>();
        var currentPage = new List<OcrLine>();
        float prevY = -1f;

        foreach (var line in linesWithBox)
        {
            if (currentPage.Count > 0 && prevY > 0 && line.BoundingBox.Y < prevY - Math.Max(80f, line.BoundingBox.Height * 3f))
            {
                pages.Add(currentPage);
                currentPage = [];
            }

            currentPage.Add(line);
            prevY = Math.Max(prevY, line.BoundingBox.Y);
        }

        if (currentPage.Count > 0)
        {
            pages.Add(currentPage);
        }

        var pageOutputs = pages
            .Select(BuildSpatialPageFromPositionedLines)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        return pageOutputs.Count > 0
            ? string.Join(Environment.NewLine + new string('─', 64) + Environment.NewLine, pageOutputs)
            : BuildSpatialTextFromRawText(!string.IsNullOrWhiteSpace(ocrResult.Text) ? ocrResult.Text : fallbackRawText);
    }

    /// <summary>
    /// Reconstruye la disposición espacial del comprobante a partir de texto OCR lineal (cuando no existen cajas delimitadoras,
    /// como en la vista previa de demostración, al re-analizar texto editado o al abrir registros previos de SQLite).
    /// </summary>
    public static string BuildSpatialTextFromRawText(string? rawOcrText)
    {
        if (string.IsNullOrWhiteSpace(rawOcrText))
        {
            return string.Empty;
        }

        const int targetWidth = 64;
        var rawLines = rawOcrText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        if (rawLines.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        var bodyStartIndex = 0;

        // 1. Identificar bloque de encabezado (antes de FECHA, CLIENTE, SEÑOR o tabla de ítems)
        // para alinear a la izquierda los datos del emisor y a la derecha el recuadro fiscal SUNAT (RUC / Tipo / Serie-Número).
        var headerLimit = Math.Min(rawLines.Count, 8);
        var leftEmitterHeader = new List<string>();
        var rightSunatBoxHeader = new List<string>();

        for (var i = 0; i < headerLimit; i++)
        {
            var line = rawLines[i];
            if (DateLabelRegex().IsMatch(line) ||
                IsCustomerOrBodyStartLine(line) ||
                ItemTableHeaderRegex().IsMatch(line) ||
                TabularItemWithUnitAndTotalRegex().IsMatch(line) ||
                SimpleQtyDescriptionTotalRegex().IsMatch(line) ||
                IsSummaryOrFooterLine(line))
            {
                bodyStartIndex = i;
                break;
            }

            bodyStartIndex = i + 1;

            // Si la línea ya tiene emisor a la izquierda y recuadro SUNAT a la derecha separados
            var tailMatch = RightColumnSunatTailRegex().Match(line);
            if (tailMatch.Success && tailMatch.Index > 2)
            {
                var leftPart = line[..tailMatch.Index].Trim();
                var rightPart = line[tailMatch.Index..].Trim();
                if (leftPart.Length > 0)
                {
                    leftEmitterHeader.Add(leftPart);
                }

                if (rightPart.Length > 0)
                {
                    rightSunatBoxHeader.Add(rightPart);
                }

                continue;
            }

            if (IsSunatBoxHeaderLine(line))
            {
                rightSunatBoxHeader.Add(Regex.Replace(line, @"\s{2,}", " "));
            }
            else
            {
                leftEmitterHeader.Add(Regex.Replace(line, @"\s{2,}", " "));
            }
        }

        if (leftEmitterHeader.Count > 0 && rightSunatBoxHeader.Count > 0)
        {
            var maxBoxLen = rightSunatBoxHeader.Max(s => s.Length);
            var boxColStart = Math.Max(30, targetWidth - maxBoxLen);
            var headerRows = Math.Max(leftEmitterHeader.Count, rightSunatBoxHeader.Count);

            for (var r = 0; r < headerRows; r++)
            {
                var leftText = r < leftEmitterHeader.Count ? leftEmitterHeader[r] : string.Empty;
                var rightText = r < rightSunatBoxHeader.Count ? rightSunatBoxHeader[r] : string.Empty;

                if (string.IsNullOrEmpty(rightText))
                {
                    sb.AppendLine(leftText);
                }
                else
                {
                    var padCount = Math.Max(2, boxColStart - leftText.Length);
                    sb.Append(leftText).Append(' ', padCount).AppendLine(rightText);
                }
            }

            if (bodyStartIndex < rawLines.Count)
            {
                sb.AppendLine();
            }
        }
        else
        {
            bodyStartIndex = 0;
        }

        var inSummarySection = false;

        for (var i = bodyStartIndex; i < rawLines.Count; i++)
        {
            var line = rawLines[i];
            var isSummary = SubtotalLineRegex().IsMatch(line) ||
                            TaxLineRegex().IsMatch(line) ||
                            (TotalLineRegex().IsMatch(line) && !line.StartsWith("SON", StringComparison.OrdinalIgnoreCase));

            if (isSummary && !inSummarySection && sb.Length > 0)
            {
                sb.AppendLine();
                inSummarySection = true;
            }
            else if (!isSummary && inSummarySection)
            {
                inSummarySection = false;
            }

            sb.AppendLine(FormatSpatialLineHeuristically(line, targetWidth, isSummary));
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildSpatialPageFromPositionedLines(IReadOnlyList<OcrLine> pageLines)
    {
        var spans = ExtractSpatialSpans(pageLines);
        if (spans.Count == 0)
        {
            return string.Empty;
        }

        // Agrupar segmentos que pertenecen a la misma fila visual horizontal según su coordenada Y
        var orderedSpans = spans
            .OrderBy(s => s.Box.Y + (s.Box.Height * 0.5f))
            .ThenBy(s => s.Box.X)
            .ToList();

        var visualRows = new List<List<SpatialSpan>>();
        foreach (var span in orderedSpans)
        {
            var spanCenterY = span.Box.Y + (span.Box.Height * 0.5f);
            var matchedRow = false;

            if (visualRows.Count > 0)
            {
                var lastRow = visualRows[^1];
                var rowAvgCenterY = lastRow.Average(r => r.Box.Y + (r.Box.Height * 0.5f));
                var rowAvgHeight = lastRow.Average(r => r.Box.Height);
                var verticalTolerance = Math.Max(6f, rowAvgHeight * 0.58f);

                if (Math.Abs(spanCenterY - rowAvgCenterY) <= verticalTolerance)
                {
                    lastRow.Add(span);
                    matchedRow = true;
                }
            }

            if (!matchedRow)
            {
                visualRows.Add([span]);
            }
        }

        foreach (var row in visualRows)
        {
            row.Sort((a, b) => a.Box.X.CompareTo(b.Box.X));
        }

        var minX = spans.Min(s => s.Box.X);
        var maxRight = spans.Max(s => s.Box.Right);
        var docPixelWidth = Math.Max(1f, maxRight - minX);

        var charPixelSamples = spans
            .Where(s => s.Text.Length >= 2 && s.Box.Width > 0)
            .Select(s => s.Box.Width / s.Text.Length)
            .OrderBy(v => v)
            .ToList();

        var medianCharPx = charPixelSamples.Count > 0
            ? charPixelSamples[charPixelSamples.Count / 2]
            : Math.Max(1f, docPixelWidth / 64f);

        var estimatedCols = medianCharPx > 0.5f
            ? (int)Math.Round(docPixelWidth / medianCharPx)
            : 64;

        var targetCols = Math.Clamp(estimatedCols, 54, 76);

        foreach (var row in visualRows)
        {
            var minRowChars = row.Sum(s => s.Text.Length) + Math.Max(0, (row.Count - 1) * 2);
            if (minRowChars + 2 > targetCols)
            {
                targetCols = Math.Min(92, minRowChars + 2);
            }
        }

        var rowHeights = visualRows
            .Select(r => r.Average(s => s.Box.Height))
            .Where(h => h > 0)
            .OrderBy(h => h)
            .ToList();

        var medianRowHeight = rowHeights.Count > 0 ? rowHeights[rowHeights.Count / 2] : 16f;

        var sb = new StringBuilder();
        float prevRowBottom = -1f;

        for (var r = 0; r < visualRows.Count; r++)
        {
            var row = visualRows[r];
            var rowMinY = row.Min(s => s.Box.Y);
            var rowMaxBottom = row.Max(s => s.Box.Bottom);

            if (r > 0 && prevRowBottom > 0)
            {
                var verticalGap = rowMinY - prevRowBottom;
                if (verticalGap > medianRowHeight * 1.15f)
                {
                    sb.AppendLine();
                }
            }

            var lineBuilder = new StringBuilder(targetCols);
            for (var k = 0; k < row.Count; k++)
            {
                var span = row[k];
                var relLeft = Math.Clamp((span.Box.X - minX) / docPixelWidth, 0f, 1f);
                var relRight = Math.Clamp((span.Box.Right - minX) / docPixelWidth, 0f, 1f);

                int desiredCol;
                if (k == row.Count - 1 && relRight >= 0.85f && relLeft >= 0.30f)
                {
                    var rightEdgeCol = (int)Math.Round(relRight * targetCols);
                    desiredCol = Math.Max(0, rightEdgeCol - span.Text.Length);
                }
                else
                {
                    desiredCol = Math.Max(0, (int)Math.Round(relLeft * (targetCols - 1)));
                    if (row.Count == 1 && desiredCol + span.Text.Length > targetCols && relLeft >= 0.15f)
                    {
                        desiredCol = Math.Max(0, targetCols - span.Text.Length);
                    }
                }

                if (k == 0)
                {
                    if (desiredCol > 0)
                    {
                        lineBuilder.Append(' ', desiredCol);
                    }

                    lineBuilder.Append(span.Text);
                }
                else
                {
                    var minAllowedCol = lineBuilder.Length + 2;
                    var targetCol = Math.Max(minAllowedCol, desiredCol);
                    lineBuilder.Append(' ', targetCol - lineBuilder.Length);
                    lineBuilder.Append(span.Text);
                }
            }

            sb.AppendLine(lineBuilder.ToString());
            prevRowBottom = rowMaxBottom;
        }

        return sb.ToString().TrimEnd();
    }

    private static List<SpatialSpan> ExtractSpatialSpans(IReadOnlyList<OcrLine> lines)
    {
        var spans = new List<SpatialSpan>();

        foreach (var line in lines)
        {
            var validWords = line.Words
                .Where(w => !string.IsNullOrWhiteSpace(w.Text) && w.BoundingBox.Width > 0 && w.BoundingBox.Height > 0)
                .OrderBy(w => w.BoundingBox.X)
                .ToList();

            if (validWords.Count > 1)
            {
                var totalChars = Math.Max(1, validWords.Sum(w => w.Text.Length));
                var avgCharWidth = validWords.Sum(w => w.BoundingBox.Width) / totalChars;

                var currentCluster = new List<OcrWord> { validWords[0] };
                for (var i = 1; i < validWords.Count; i++)
                {
                    var prev = currentCluster[^1];
                    var next = validWords[i];

                    var sameBox = Math.Abs(prev.BoundingBox.X - next.BoundingBox.X) < 0.5f &&
                                  Math.Abs(prev.BoundingBox.Width - next.BoundingBox.Width) < 0.5f;

                    var gap = next.BoundingBox.X - prev.BoundingBox.Right;
                    var maxPhraseGap = Math.Max(avgCharWidth * 2.4f, prev.BoundingBox.Height * 0.85f);

                    if (sameBox || gap <= maxPhraseGap)
                    {
                        currentCluster.Add(next);
                    }
                    else
                    {
                        spans.Add(BuildSpanFromWordCluster(currentCluster));
                        currentCluster = [next];
                    }
                }

                if (currentCluster.Count > 0)
                {
                    spans.Add(BuildSpanFromWordCluster(currentCluster));
                }
            }
            else if (line.BoundingBox.Width > 0 && line.BoundingBox.Height > 0)
            {
                var cleanText = Regex.Replace(line.Text.Trim(), @"\s{2,}", " ");
                if (cleanText.Length > 0)
                {
                    spans.Add(new SpatialSpan(cleanText, line.BoundingBox));
                }
            }
        }

        return spans;
    }

    private static SpatialSpan BuildSpanFromWordCluster(List<OcrWord> cluster)
    {
        var text = string.Join(" ", cluster.Select(w => w.Text.Trim()));
        var minX = cluster.Min(w => w.BoundingBox.X);
        var minY = cluster.Min(w => w.BoundingBox.Y);
        var maxRight = cluster.Max(w => w.BoundingBox.Right);
        var maxBottom = cluster.Max(w => w.BoundingBox.Bottom);
        return new SpatialSpan(text, new OcrBoundingBox(minX, minY, maxRight - minX, maxBottom - minY));
    }

    private static bool IsSunatBoxHeaderLine(string line) =>
        line.StartsWith("RUC", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("R.U.C", StringComparison.OrdinalIgnoreCase) ||
        FacturaRegexCheck(line) ||
        BoletaRegexCheck(line) ||
        line.Contains("RECIBO POR HONORARIOS", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("RECIBO DE HONORARIOS", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("NOTA DE CR", StringComparison.OrdinalIgnoreCase) ||
        HeaderSeriesNumberCheckRegex().IsMatch(line);

    private static bool FacturaRegexCheck(string line) =>
        line.StartsWith("FACTURA", StringComparison.OrdinalIgnoreCase) ||
        line.Equals("FACTURA ELECTRONICA", StringComparison.OrdinalIgnoreCase) ||
        line.Equals("FACTURA ELECTRÓNICA", StringComparison.OrdinalIgnoreCase);

    private static bool BoletaRegexCheck(string line) =>
        line.StartsWith("BOLETA", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("B0LETA", StringComparison.OrdinalIgnoreCase);

    private static string FormatSpatialLineHeuristically(string line, int targetWidth, bool isSummary)
    {
        var segments = Regex.Split(line.Trim(), @"\s{2,}")
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        // Si es línea de resumen (OP. GRAVADA, IGV, IMPORTE TOTAL) pero tenía un solo espacio antes del monto final
        if (isSummary && segments.Count == 1)
        {
            var lastAmountMatch = TrailingSummaryAmountSplitRegex().Match(line);
            if (lastAmountMatch.Success)
            {
                segments = [lastAmountMatch.Groups[1].Value.Trim(), lastAmountMatch.Groups[2].Value.Trim()];
            }
        }

        if (segments.Count == 1)
        {
            var single = segments[0];
            // Si es línea tabular de ítem con espacios simples ("2 UND CAFE 22.50 45.00"), separar columnas de precios a la derecha
            var tabularMatch = TabularItemWithUnitAndTotalRegex().Match(single);
            if (tabularMatch.Success)
            {
                var unitPart = string.IsNullOrWhiteSpace(tabularMatch.Groups[2].Value) ? string.Empty : $" {tabularMatch.Groups[2].Value}";
                var leftDesc = $"{tabularMatch.Groups[1].Value}{unitPart} {tabularMatch.Groups[3].Value}".Trim();
                var unitPrice = tabularMatch.Groups[4].Value.Trim();
                var totalPrice = tabularMatch.Groups[5].Value.Trim();
                segments = [leftDesc, unitPrice, totalPrice];
            }
            else
            {
                return single;
            }
        }

        if (isSummary && segments.Count >= 2)
        {
            var amount = segments[^1];
            var label = string.Join(" ", segments.Take(segments.Count - 1));
            var labelCol = Math.Max(0, targetWidth - amount.Length - 2 - Math.Max(22, label.Length));
            var amountCol = Math.Max(labelCol + label.Length + 2, targetWidth - amount.Length);
            return new string(' ', labelCol) + label + new string(' ', amountCol - labelCol - label.Length) + amount;
        }

        if (segments.Count == 2)
        {
            var left = segments[0];
            var right = segments[1];
            var pad = Math.Max(2, targetWidth - left.Length - right.Length);
            return left + new string(' ', pad) + right;
        }

        if (segments.Count >= 3)
        {
            var totalColText = segments[^1];
            var unitColText = segments[^2];
            var descText = string.Join(" ", segments.Take(segments.Count - 2));

            var totalEnd = targetWidth;
            var totalStart = Math.Max(descText.Length + unitColText.Length + 4, totalEnd - totalColText.Length);
            var unitStart = Math.Max(descText.Length + 2, totalStart - 3 - unitColText.Length);

            var sb = new StringBuilder(targetWidth);
            sb.Append(descText);
            sb.Append(' ', Math.Max(2, unitStart - sb.Length));
            sb.Append(unitColText);
            sb.Append(' ', Math.Max(2, totalStart - sb.Length));
            sb.Append(totalColText);
            return sb.ToString();
        }

        return line;
    }

    private readonly record struct SpatialSpan(string Text, OcrBoundingBox Box);

    [GeneratedRegex(@"^\s*(?:[FBE][A-Z0-9]{3}|0\d{2,3}|T\d{2,3})\s*[-–—:]\s*(?:N[°ºoer.]*\s*)?\d{2,9}\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeaderSeriesNumberCheckRegex();

    [GeneratedRegex(@"^(.+?)\s+((?:S/\.?|US\$|\$)?\s*\d+(?:[.,]\d{3})*[.,]\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingSummaryAmountSplitRegex();

    [GeneratedRegex(@"^\s*(?:QR|C[OÓ]DIGO\s+QR)\s*[:=-]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QrLabelPrefixRegex();

    [GeneratedRegex(@"^\d{11}$", RegexOptions.CultureInvariant)]
    private static partial Regex ElevenDigitsRegex();

    [GeneratedRegex(@"^\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex TwoDigitsRegex();

    [GeneratedRegex(@"^(?:[FBE][A-Z0-9]{3}|\d{3,4})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SunatQrSeriesRegex();

    [GeneratedRegex(@"^\d{1,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex SunatQrCorrelativeRegex();

    [GeneratedRegex(@"^(?:MONEDA|CURRENCY)\s*[:=]\s*([A-Z]{3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitQrCurrencyTagRegex();

    [GeneratedRegex(@"^\d{1,3}(,\d{3})+$", RegexOptions.CultureInvariant)]
    private static partial Regex CommaThousandsRegex();

    [GeneratedRegex(@"^\d{1,3}(\.\d{3})+$", RegexOptions.CultureInvariant)]
    private static partial Regex DotThousandsRegex();

    [GeneratedRegex(@"^\d{1,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex OneOrTwoDigitsRegex();

    [GeneratedRegex(@"(?:RAZ[OÓ]N\s+SOCIAL|EMISOR|EMPRESA)\s*[:.-]+\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitIssuerLabelRegex();

    [GeneratedRegex(@"^\s*DE\s*[:.]\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnerDeLineRegex();

    [GeneratedRegex(@"\s+(?:R\.?\s*U\.?\s*C\.?|B[O0]LET[AÁ]|FACTUR[AÁ]|RECIB[O0]\s+(?:P[O0]R|DE)\s+H[O0]N[O0]RARI[O0]S|NOTA\s+DE\s+CR).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RightColumnSunatTailRegex();

    [GeneratedRegex(@"\b(S\.?A\.?C\.?|S\.?A\.?A\.?|S\.?R\.?L\.?|E\.?I\.?R\.?L\.?|S\.?A\.?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CorporateSuffixRegex();

    [GeneratedRegex(@"(?:FECHA(\s+DE)?\s+EMISI[OÓ]N|F\.\s*EMISI[OÓ]N|FEC\.\s*EMISI[OÓ]N|FECHA|EMISI[OÓ]N)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DateLabelRegex();

    [GeneratedRegex(@"\b(?:D[IÍ]A\s+MES\s+A[ÑN]O|MES\s+A[ÑN]O)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DayMonthYearBoxHeaderRegex();

    [GeneratedRegex(@"\b(0?[1-9]|[12]\d|3[01])[\s|/.\-]+(0?[1-9]|1[0-2])[\s|/.\-]+(20\d{2}|\d{2})\b", RegexOptions.CultureInvariant)]
    private static partial Regex SpacedDayMonthYearNumbersRegex();

    [GeneratedRegex(@"\b(20\d{2})[-/\.](0[1-9]|1[0-2])[-/\.](0[1-9]|[12]\d|3[01])\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"\b(0?[1-9]|[12]\d|3[01])[-/\.](0?[1-9]|1[0-2])[-/\.](20\d{2}|\d{2})\b", RegexOptions.CultureInvariant)]
    private static partial Regex DmyDateRegex();

    [GeneratedRegex(@"\b(0?[1-9]|[12]\d|3[01])\s+(?:DE\s+)?(ENERO|FEBRERO|MARZO|ABRIL|MAYO|JUNIO|JULIO|AGOSTO|SETIEMBRE|SEPTIEMBRE|OCTUBRE|NOVIEMBRE|DICIEMBRE|ENE|FEB|MAR|ABR|MAY|JUN|JUL|AGO|SET|SEP|OCT|NOV|DIC)\s+(?:DE[L]?\s+)?(20\d{2}|\d{2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TextualSpanishDateRegex();

    [GeneratedRegex(@"(?:(?<![A-Za-z])USD(?=\b|\d)|US\$|\bD[OÓ]LARES(?:\s+AMERICANOS)?\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsdCurrencyRegex();

    [GeneratedRegex(@"(?:(?<![A-Za-z])PEN(?=\b|\d)|\bSOLES\b|S/(?!N\b)\.?|SI\.|S1\.|5/\.|(?<![A-Za-z0-9])S[;:,'](?=\s+\d))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PenCurrencyRegex();

    [GeneratedRegex(@"(?:€|£|R\$|\b(?:EUR|EUROS?|GBP|CLP|BRL|MXN|COP|ARS|BOB)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnsupportedCurrencyRegex();

    [GeneratedRegex(@"(?:OP(?:ERACI[OÓ]N(?:ES)?)?[.\-\s,:]*G[RL1]AV(?:AD[AOUEI]?S?|ACLAS?|ADT[I1]?S|A\.?|\.)?|BASE\s+IMP(?:ONIBLE|\.)?|SUB\s*[-]?\s*T[O0]TAL|VAL[O0]R\s+(?:DE\s+)?VENTA|MONTO\s+NETO|\bNETO\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SubtotalLineRegex();

    [GeneratedRegex(@"(?:OP(?:ERACI[OÓ]N(?:ES)?)?[.\-\s,:]*G[RL1]AV(?:AD[AOUEI]?S?|ACLAS?|ADT[I1]?S|A\.?|\.)?|BASE\s+IMP(?:ONIBLE|\.)?|SUB\s*[-]?\s*T[O0]TAL|VAL[O0]R\s+(?:DE\s+)?VENTA)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HighPrioritySubtotalRegex();

    [GeneratedRegex(@"(?:BASE\s+IMP(?:ONIBLE|\.)?|SUB\s*[-]?\s*T[O0]TAL|VAL[O0]R\s+(?:DE\s+)?VENTA)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitSubtotalOnlyRegex();

    [GeneratedRegex(@"(?:EXONERAD|INAFECT|GRATUIT|NO\s+GRAVAD|RETENCI[OÓ]N|PERCEPCI[OÓ]N|DESCUENTO|DSCTO|DCTO)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonSubtotalConceptRegex();

    [GeneratedRegex(@"(?:RETENCI[OÓ]N|PERCEPCI[OÓ]N|DETRACCI[OÓ]N|DESCUENTO|DSCTO|DCTO|ICBPER|OTROS\s+(?:TRIBUTOS|CARGOS))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonTaxConceptRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[Iil1]\.?G\.?[VvSs]\.?|[Iil1]\s*\.?\s*G\s*\.?\s*[Vv]\s*\.?|IMPUEST[O0]\s+GENERAL\s+A\s+LAS\s+VENTAS)(?![A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaxLineRegex();

    [GeneratedRegex(@"(?:IMP(?:ORTE|\.)?\s+T[O0]TAL|T[O0]TAL\s+NETO(?:\s+(?:RECIBIDO|A\s+PAGAR|A\s+RECIBIR))?|T[O0]TAL\s+(?:[aá48uo0]\s+)?PAG[AEUO]R|T[O0]TAL\s+VENTA|PRECIO\s+VENTA|T[O0]TAL\s+GENERAL|T[O0]TAL\s+PAGADO|T[O0]TAL\s+(?:POR\s+)?H[O0]N[O0]RARI[O0]S|MONTO\s+T[O0]TAL|T[O0]TAL\s*(?:S/\.?|SI\.?|US\$|\$|PEN|USD)|\bT[O0]TAL\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TotalLineRegex();

    [GeneratedRegex(@"(?:IMP(?:ORTE|\.)?\s+T[O0]TAL|T[O0]TAL\s+NETO(?:\s+(?:RECIBIDO|A\s+PAGAR|A\s+RECIBIR))?|T[O0]TAL\s+(?:[aá48uo0]\s+)?PAG[AEUO]R|T[O0]TAL\s+VENTA|T[O0]TAL\s+GENERAL)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HighestPriorityTotalRegex();

    [GeneratedRegex(@"(?:T[O0]TAL\s*(?:S/\.?|SI\.?|US\$|\$|PEN|USD)|PRECIO\s+VENTA|MONTO\s+T[O0]TAL|T[O0]TAL\s+PAGADO|T[O0]TAL\s+(?:POR\s+)?H[O0]N[O0]RARI[O0]S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MediumPriorityTotalRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:SUB\s*[-]?\s*T[O0]TAL|OP(?:ERACI[OÓ]N(?:ES)?)?[.\-\s,:]*G[RL1]AV|BASE\s+IMP(?:ONIBLE|\.)?|VAL[O0]R\s+(?:DE\s+)?VENTA|I\.?\s*G\.?\s*V\.?|IMPUEST[O0]\s+GENERAL\s+A\s+LAS\s+VENTAS|IMP(?:ORTE|\.)?\s+T[O0]TAL|T[O0]TAL\s+NETO|T[O0]TAL\s+(?:[aá48uo0]\s+)?PAG[AEUO]R|RETENCI[OÓ]N|PERCEPCI[OÓ]N|DESCUENTO|ICBPER|OTROS\s+(?:TRIBUTOS|CARGOS)|T[O0]TAL\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NextSummaryKeywordRegex();

    [GeneratedRegex(@"^\s*T[O0]TAL\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingTaxTotalQualifierRegex();

    [GeneratedRegex(@"(?:ICBPER|ICBP[EF]R|\bBPLR\b|OP[.\-\s]*EXONERAD|OP[.\-\s]*INAFECT|PROPINA|SERVICIO|RECARGO|DESCUENTO|REDONDEO|RETENCI[OÓ]N|PERCEPCI[OÓ]N)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherChargesRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9.,])([+-]?\d[\d.,]*|[+-]?[.,]\d+)(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex StrictAmountTokenCandidateRegex();

    [GeneratedRegex(@"(?:S/(?!N\b)\.?|US\$|\$|€|£|R\$|\b(?:PEN|USD|EUR|GBP|SOLES|D[OÓ]LARES|EUROS?)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPrefixCleanupRegex();

    [GeneratedRegex(@"(?:\bM\.?\s*N\.?\b|\bM/N\b|\bNUEVOS?\s+SOLES\b|\bAMERICANOS?\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabelCurrencyQualifierCleanupRegex();

    [GeneratedRegex(@"(?:S/(?!N\b)\.?|US\$|\$|€|£|R\$|\b(?:PEN|USD|EUR))\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingCurrencyBeforeTokenRegex();

    [GeneratedRegex(@"^[:\s]*(?:S/?\.?|US\$|\$|€|£|PEN|USD|EUR)?\s*[:\s]*([+-]?\d[\d.,]*|[+-]?[.,]\d+)\s*(?:S/\.?|PEN|USD|EUR|SOLES|M\.?N\.?)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneStrictCandidateLineRegex();

    [GeneratedRegex(@"\b(?:YAPE|PLIN|PAGOS?\s+REALIZADOS?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PaymentLineRegex();

    [GeneratedRegex(@"(?:\b[DJ)]?ES?CR?IPCI[OÓ]?N?\b|\)PCRIPCI[OÓ]N|\bDESCIPCI[OÓ]?N?\b|\b(?:[C'eE¿""]?\s*ANT(?:IDAD|\.)?|CUL)\s+P?[IRJE]?[EIOCU]?CI[O0]\b|\bEANT\s+(?:ECIO|PJCCIO)\b|\bP\.?\s*UNIT(?:ARIO)?\b|\bVALOR\s+UNIT\b|^\s*(?:[C']?ANT(?:IDAD|\.)?|ANT|PR[EIOCU]CI[O0]|PIECIO|IMPORTE|DETALLE)\s*$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItemTableHeaderRegex();

    [GeneratedRegex(@"(\d+(?:[.,]\d{3})*[.,]\d{2})[.,;}\])]+\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingPriceNoisePunctuationRegex();

    [GeneratedRegex(@"^(?:['""*\-.\s]*(?:T|I'|r)?AB\b|['""*\-.\s]*CAP\b|['""*\-.\s]*AMP\b|['""*\-.\s]*(?:C|['*])?AJ\.?X|['""*\-.\s]*CJAX|['""*\-.\s]*FCO\.?|['""*\-.\s]*FRASCO\b|['""*\-.\s]*BLIST|['""*\-.\s]*SOB\b|\d+(?:[.,]\d+)?\s*(?:MG|ML|GR|MCG|CC)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingDosageOrPackagingRegex();

    [GeneratedRegex(@"(?:(?:C|['*])?AJ\.?X[0-9IOl(]{1,3}\s+[A-Z0-9.]{3,}|CJAX\d+\s+[A-Z]{2,}|FCO\.?X?[0-9Iil.]+(?:S?ML)\s+[A-Z]{2,}|\b(?:PL\.?CO|PT\.?CO|GABLAN|OABLAN|GABI\.AN|GARLAN|MEDIFARMA|MEDFARMA|LABO)\b)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClosedItemPackagingTailRegex();

    [GeneratedRegex(@"\b\d+\s*(?:MG|SMG|MCG|ML|CC)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContainsProductDosagePatternRegex();

    [GeneratedRegex(@"(?:^\s*1?[DJ]?IRECCI[OÓ]N\b|^\s*D\.?N\.?I\.?\b|^\s*CH?[LI]E?NTE\b|^\s*SE[ÑN]OR(?:ES)?\b|\bB[O0]L\s*[EÉÈË]?\s*[TI1L]?\s*[AÁÀÄ]\b|\bFACTURA\s+ELECTR[OÓ]NICA\b|\b[FBE][0O]\d{2}\s*[\-\s]\s*\d{5,8}\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CustomerOrDocHeaderEndRegex();

    [GeneratedRegex(@"(?:\b[DJ]?ESCR?IPCI[OÓ]?N?\b|\bDESCIPCI[OÓ]?N?\b|\b(?:[C']?ANT(?:IDAD|\.)?|CUL)\s+PR[EIOCU]CI[O0]\b|\bCUL\s+PIECIO\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InlineTableHeaderNoiseRegex();

    [GeneratedRegex(@"^\s*(F\s*[0-9IiLlOo]{1,3})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneFractionCodeRegex();

    [GeneratedRegex(@"(?:^|\s+)(F\s*[0-9IiLlOo]{1,3})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingFractionCodeRegex();

    [GeneratedRegex(@"\(?\s*\d{1,2}(?:[.,]\d{1,2})?\s*%\s*\)?", RegexOptions.CultureInvariant)]
    private static partial Regex PercentTokenRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:SI\.|S1\.|5/\.|S[;:,'](?=\s|$|\d))\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoisySolesSymbolRegex();

    [GeneratedRegex(@"^\s+([A-Za-zÁÉÍÓÚÑáéíóúñ]{2,})\b", RegexOptions.CultureInvariant)]
    private static partial Regex FollowingAlphaWordRegex();

    [GeneratedRegex(@"(?:OP(?:ERACI[OÓ]N(?:ES)?)?[.\-\s,:]*(?:EXONERAD|INAFECT|GRATUIT|NO\s+GRAVAD)|EXONERAD[AO]S?|INAFECT[AO]S?|GRATUIT[AO]S?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonSubtotalTaxOperationLineRegex();

    [GeneratedRegex(@"(S/(?!N\b)\.?|US\$|\$|€|£|R\$)(?=[+-]?\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GluedCurrencySymbolPrefixRegex();

    [GeneratedRegex(@"(?<![A-Za-z])(PEN|USD|EUR)(?=[+-]?\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GluedCurrencyCodePrefixRegex();

    [GeneratedRegex(@"(\d[\d.,]*[.,])([0-9Oo]{2})(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex ContextualDecimalTailLetterZeroRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(\d+[Oo]+)([.,]\d{2})(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex ContextualIntPartLetterZeroRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[Iil|!]\s*(\d)([0-9?])(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex NoisyLeadingOneCentsRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[UuOo]\s*[.,]?\s*00\b", RegexOptions.CultureInvariant)]
    private static partial Regex NoisyZeroAmountRegex();

    [GeneratedRegex(@"(\d{1,5})\s*['’,]\s*[Oo]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex NoisyDecimalTailRegex();

    [GeneratedRegex(@"(\d)\s*([.,])\s*(\d{2})\b", RegexOptions.CultureInvariant)]
    private static partial Regex SpacedDecimalSeparatorRegex();

    [GeneratedRegex(@"(?<![.,\d])(\d{1,4})\s+(\d{2})(?![.,\d])", RegexOptions.CultureInvariant)]
    private static partial Regex SpacedCentsAmountRegex();

    [GeneratedRegex(@"(?:S/\.?|US\$|\$|PEN|USD)?\s*(\d{1,3}(?:[.,]\d{3})*[.,]\d{2}|\d+[.,]\d{2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MoneyAmountRegex();

    [GeneratedRegex(@"\b(\d{3,4})\b(?!\s*%)", RegexOptions.CultureInvariant)]
    private static partial Regex ImplicitCentsSummaryNumberRegex();

    [GeneratedRegex(@"^[:\-\s]*(?:S/?\.?|US\$|\$|PEN|USD)?\s*[:\-\s]*(\d{1,3}(?:[.,]\d{3})*[.,]\d{2}|\d+[.,]\d{2})\s*(?:S/\.?|PEN|USD|SOLES)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneMoneyLineRegex();

    [GeneratedRegex(@"^[:\-\s]*(?:S/?\.?|US\$|\$|PEN|USD)?\s*[:\-\s]*(\d{3,4})\s*(?:S/\.?|PEN|USD|SOLES)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneImplicitCentsLineRegex();

    [GeneratedRegex(@"\bSON\s*[:.]?\s*([A-ZÁÉÍÓÚÑ\s]+?)(?:\s+CON\s+([0-9Oo]{2})\s*[/']\s*1[0Oo]{2}|\s+Y\s+([0-9Oo]{1,2})\s*[/']\s*[1lI][0Oo]{2}|\s+([0-9Oo]{2})\s*[/']\s*1[0Oo]{2})?\s+(?:NUEVOS\s+)?(?:[SZB]OLES|D[OÓ]LARES)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SonSpanishWordsRegex();

    [GeneratedRegex(@"^\s*(\d+(?:[.,]\d{1,3})?)\s+(?:(NIU|UND|UNID|UNI|KG|KGM|GLN|GAL|LTR|LT|PZA|CJ|CAJ|BOL|SERV|ZZ)\s+)?(.+?)\s+(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s+(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TabularItemWithUnitAndTotalRegex();

    [GeneratedRegex(@"^\s*(\d+(?:[.,]\d{1,3})?)\s*(NIU|UND|UNID|UNI|KG|KGM|GLN|GAL|LTR|LT|PZA)?\s*[xX*]\s*(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s+(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThermalMultiplierLineRegex();

    [GeneratedRegex(@"^\s*(\d+(?:[.,]\d{1,3})?)\s+(?:(NIU|UND|UNID|UNI|KG|KGM|GLN|GAL|LTR|LT|PZA|SERV|ZZ)\s+)?([A-Za-zÁÉÍÓÚÑáéíóúñ].+?)\s+(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SimpleQtyDescriptionTotalRegex();

    [GeneratedRegex(@"^\s*['"".,*\-]*([A-Za-z0-9ÁÉÍÓÚÑáéíóúñ<].+?)\s+(F\s*[0-9IiLlOo]{1,3}|\d+(?:[.,]\d{1,2})?)\s+(?:(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s+)?(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionFirstItemRegex();

    [GeneratedRegex(@"^\s*['"".,*\-]*([A-Za-z0-9ÁÉÍÓÚÑáéíóúñ<].+?)\s+(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionWithTrailingPriceRegex();
}
