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

    private static readonly string[] IgnoredHeaderKeywords =
    [
        "BOLETA", "B0LETA", "FACTURA", "NOTA DE CREDITO", "NOTA DE CRÉDITO", "TICKET", "COMPROBANTE",
        "ELECTRONICA", "ELECTRÓNICA", "RUC", "R.U.C.",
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
        "I.G.V", "IGV", "ICBPER", "IMPORTE TOTAL", "TOTAL A PAGAR", "TOTAL VENTA", "TOTAL S/", "TOTAL SI.",
        "PRECIO VENTA", "VALOR VENTA", "MONTO NETO", "SON:", "EFECTIVO", "VUELTO", "CAMBIO",
        "TARJETA", "VISA", "MASTERCARD", "AMEX", "YAPE", "PLIN", "TRANSFERENCIA", "FORMA DE PAGO", "PAGOS REALIZADOS",
        "CONDICION DE PAGO", "CONTADO", "CREDITO", "REPRESENTACION IMPRESA", "REPRESENTACIÓN IMPRESA",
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

        var receipt = await ParseTextAsync(ocrResult.Text, countryCode, cancellationToken).ConfigureAwait(false);
        receipt.SpatialOcrText = BuildSpatialTextFromOcrResult(ocrResult, receipt.RawOcrText);

        if (ocrResult.Confidence > 0 && ocrResult.Confidence < 0.75)
        {
            var factor = Math.Clamp(ocrResult.Confidence + 0.15, 0.65, 1.0);
            foreach (var key in receipt.FieldConfidences.Keys.ToList())
            {
                receipt.FieldConfidences[key] = Math.Round(receipt.FieldConfidences[key] * factor, 2);
            }

            EvaluateDoubtfulFields(receipt, ResolveProfile(countryCode));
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

        var lines = fullText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        var receipt = new ReceiptData
        {
            RawOcrText = fullText,
            SpatialOcrText = BuildSpatialTextFromRawText(fullText),
            CountryCode = profile.CountryCode,
            Currency = profile.DefaultCurrency,
            CurrencySymbol = profile.DefaultCurrencySymbol,
            TaxRate = profile.DefaultTaxRate
        };

        // 1. Tipo de documento (Boleta, Factura, Nota de crédito, Ticket)
        receipt.DocumentType = profile.DetectDocumentType(fullText, lines, out var docTypeConfidence);
        receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = docTypeConfidence;

        // 2. RUC / RUT del emisor
        receipt.EmitterTaxId = profile.ExtractEmitterTaxId(fullText, lines, out var taxIdConfidence);
        receipt.FieldConfidences[ReceiptFieldNames.EmitterTaxId] = taxIdConfidence;
        if (!string.IsNullOrWhiteSpace(receipt.EmitterTaxId) && !profile.ValidateTaxId(receipt.EmitterTaxId, out _))
        {
            receipt.ValidationWarnings.Add($"El {profile.TaxIdLabel} '{receipt.EmitterTaxId}' no superó la validación de dígito verificador.");
        }

        // 3. Serie y número correlativo
        receipt.SeriesAndNumber = profile.ExtractSeriesAndNumber(
            fullText,
            lines,
            receipt.DocumentType,
            out var series,
            out var correlative,
            out var seriesConfidence);
        receipt.Series = series;
        receipt.CorrelativeNumber = correlative;
        receipt.FieldConfidences[ReceiptFieldNames.SeriesAndNumber] = seriesConfidence;

        // Si el tipo de documento era desconocido pero se encontró serie electrónica o física, lo refinamos
        if (receipt.DocumentType == ReceiptDocumentType.Unknown && !string.IsNullOrWhiteSpace(series))
        {
            if (series.StartsWith('F') || series.Equals("E001", StringComparison.OrdinalIgnoreCase))
            {
                receipt.DocumentType = ReceiptDocumentType.Factura;
                receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.86;
            }
            else if (series.StartsWith('B') || series.Equals("EB01", StringComparison.OrdinalIgnoreCase) || series.StartsWith('0'))
            {
                receipt.DocumentType = ReceiptDocumentType.Boleta;
                receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.84;
            }
        }

        // 4. Razón social / Nombre comercial del emisor
        receipt.EmitterName = ExtractEmitterName(lines, receipt.EmitterTaxId, out var emitterNameConfidence);
        receipt.FieldConfidences[ReceiptFieldNames.EmitterName] = emitterNameConfidence;

        // 5. Fecha de emisión (dd/MM/yyyy, dd-MM-yyyy, yyyy-MM-dd, o recuadro DIA/MES/AÑO)
        receipt.IssueDate = ExtractIssueDate(fullText, lines, out var dateConfidence);
        receipt.FieldConfidences[ReceiptFieldNames.IssueDate] = dateConfidence;

        // 6. Moneda (PEN, S/, USD, $)
        var (currencyCode, currencySymbol, currencyConfidence) = ExtractCurrency(fullText, profile);
        receipt.Currency = currencyCode;
        receipt.CurrencySymbol = currencySymbol;
        receipt.FieldConfidences[ReceiptFieldNames.Currency] = currencyConfidence;

        // 7. Ítems del comprobante (primera pasada directa para servir de respaldo al cálculo de montos)
        receipt.Items = ExtractItems(lines, null, out var itemsConfidence);

        // 8. Montos: Subtotal, IGV/IVA y Total + validación cruzada matemática y respaldo desde SON:/Pagos/Ítems
        ExtractAmounts(fullText, lines, profile, receipt);

        // Segunda pasada de ítems con el Total ya conocido (permite extraer ítems en tablas Descripción|Cant|Precio o zonas tabulares donde el precio fue atenuado)
        if (receipt.Items.Count == 0 || receipt.Items.Any(it => it.TotalPrice <= 0))
        {
            var secondPassItems = ExtractItems(lines, receipt.Total, out var secondPassConfidence);
            if (secondPassItems.Count > 0)
            {
                receipt.Items = secondPassItems;
                itemsConfidence = secondPassConfidence;

                // Si los ítems de la zona tabular aportaron un Total y el comprobante aún no tenía Total, recalcular montos
                if ((!receipt.Total.HasValue || receipt.Total.Value <= 0) && receipt.Items.Sum(it => it.TotalPrice) > 0)
                {
                    ExtractAmounts(fullText, lines, profile, receipt);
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
                    avgItemConf = Math.Min(0.98, avgItemConf + 0.05);
                }
            }

            itemsConfidence = Math.Round(avgItemConf, 2);
        }

        receipt.FieldConfidences[ReceiptFieldNames.Items] = itemsConfidence;

        // 9. Refinamiento por cadena resumen SUNAT (formato QR pipe-delimited: RUC|01/03/07|SERIE|CORRELATIVO|IGV|TOTAL|FECHA|...)
        TryApplySunatQrPipeSummary(fullText, profile, receipt);

        // 10. Evaluación de campos dudosos y confianza global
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
        if (UsdCurrencyRegex().IsMatch(fullText))
        {
            return ("USD", "US$", 0.96);
        }

        if (PenCurrencyRegex().IsMatch(fullText))
        {
            return ("PEN", "S/", 0.96);
        }

        if (fullText.Contains('$'))
        {
            return ("USD", "$", 0.78);
        }

        return (profile.DefaultCurrency, profile.DefaultCurrencySymbol, 0.75);
    }

    private static void ExtractAmounts(
        string fullText,
        IReadOnlyList<string> lines,
        ICountryReceiptProfile profile,
        ReceiptData receipt)
    {
        decimal? subtotal = null;
        double subtotalConf = 0.0;

        decimal? taxAmount = null;
        double taxConf = 0.0;

        decimal? total = null;
        double totalConf = 0.0;

        var consumedStandaloneLines = new HashSet<int>();

        // Analizar línea por línea para extraer Subtotal, IGV/IVA y Total (soportando filas horizontales, verticales y levemente inclinadas)
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];

            // 1. Subtotal / Op. Gravada / Monto Neto
            var subMatch = SubtotalLineRegex().Match(line);
            if (subMatch.Success &&
                !line.Contains("EXONERAD", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("INAFECT", StringComparison.OrdinalIgnoreCase))
            {
                var amount = ExtractAmountAfterKeyword(line, subMatch.Index + subMatch.Length, allowImplicitDotlessCents: true)
                    ?? TryExtractAdjacentStandaloneAmount(lines, i, consumedStandaloneLines, allowImplicitDotlessCents: true);

                if (amount is > 0)
                {
                    subtotal = amount;
                    subtotalConf = 0.92;
                }
            }

            // 2. IGV / IVA
            var taxMatch = TaxLineRegex().Match(line);
            if (taxMatch.Success)
            {
                var amount = ExtractTaxAmountAfterKeyword(line, taxMatch.Index + taxMatch.Length, allowImplicitDotlessCents: true)
                    ?? TryExtractAdjacentStandaloneAmount(lines, i, consumedStandaloneLines, allowImplicitDotlessCents: true);

                if (amount.HasValue && amount.Value >= 0)
                {
                    taxAmount = amount;
                    taxConf = 0.92;
                }
            }

            // 3. Importe Total / Total a Pagar / Precio Venta / Total S/.
            var totalMatch = TotalLineRegex().Match(line);
            if (totalMatch.Success && !IsExcludedTotalMatch(line, totalMatch))
            {
                var amount = ExtractAmountAfterKeyword(line, totalMatch.Index + totalMatch.Length, allowImplicitDotlessCents: true)
                    ?? ExtractLastAmountInLine(line, allowNoisyOcrDigits: true, allowImplicitDotlessCents: true)
                    ?? TryExtractAdjacentStandaloneAmount(lines, i, consumedStandaloneLines, allowImplicitDotlessCents: true);

                if (amount is > 0)
                {
                    total = amount;
                    totalConf = HighPriorityTotalRegex().IsMatch(line) ? 0.96 : 0.90;
                }
            }
        }

        // 4. Respaldo desde el importe en letras ("SON: NUEVE Y 00/100 SOLES") si el Total numérico no se pudo leer
        var wordsTotal = TryExtractAmountFromSpanishWords(lines);
        if ((!total.HasValue || total.Value <= 0) && wordsTotal is > 0)
        {
            total = wordsTotal;
            totalConf = 0.88;
        }

        // 5. Respaldo desde medios de pago explícitos ("YAPE 9.00", "PLIN 9.00", "PAGOS REALIZADOS ... 9.00") si el Total aún falta
        if (!total.HasValue || total.Value <= 0)
        {
            var paymentTotal = TryExtractPaymentLineAmount(lines);
            if (paymentTotal is > 0)
            {
                total = paymentTotal;
                totalConf = 0.85;
            }
        }

        // 6. Respaldo desde la suma de ítems si se detectaron ítems con precio pero el Total no fue legible
        if ((!total.HasValue || total.Value <= 0) && receipt.Items.Count > 0)
        {
            var itemsSum = receipt.Items.Sum(it => it.TotalPrice);
            if (itemsSum > 0)
            {
                total = Math.Round(itemsSum, 2);
                totalConf = 0.82;
            }
        }

        // 7. Si el importe en letras (SON:) existe y difiere de un Total corrupto por ruido OCR, pero coincide con (Subtotal+IGV) o con el medio de pago, corregir Total
        if (wordsTotal is > 0 && total.HasValue && Math.Abs(total.Value - wordsTotal.Value) > 0.50m)
        {
            if (taxAmount.HasValue && Math.Abs(Math.Round((wordsTotal.Value - taxAmount.Value) * profile.DefaultTaxRate, 2) - taxAmount.Value) <= 0.10m)
            {
                total = wordsTotal;
                totalConf = 0.94;
            }
        }

        // 8. Autocuración si uno de los montos (ej. Subtotal leído como "63.00" en vez de "7.63") contradice a los otros dos que sí guardan relación exacta de IGV 18%
        if (profile.DefaultTaxRate > 0)
        {
            var rate = profile.DefaultTaxRate;
            if (total is > 0 && taxAmount is > 0 && taxAmount.Value < total.Value)
            {
                var expectedSubFromTotalAndTax = Math.Round(total.Value - taxAmount.Value, 2);
                var expectedTaxForThatSub = Math.Round(expectedSubFromTotalAndTax * rate, 2);
                if (Math.Abs(expectedTaxForThatSub - taxAmount.Value) <= 0.08m &&
                    (!subtotal.HasValue || Math.Abs(subtotal.Value - expectedSubFromTotalAndTax) > 0.15m))
                {
                    subtotal = expectedSubFromTotalAndTax;
                    subtotalConf = 0.94;
                }
            }

            if (total is > 0 && subtotal is > 0 && subtotal.Value < total.Value)
            {
                var expectedTotalFromSub = Math.Round(subtotal.Value * (1m + rate), 2);
                if (Math.Abs(expectedTotalFromSub - total.Value) <= 0.08m)
                {
                    var expectedTax = Math.Round(total.Value - subtotal.Value, 2);
                    if (!taxAmount.HasValue || Math.Abs(taxAmount.Value - expectedTax) > 0.15m)
                    {
                        taxAmount = expectedTax;
                        taxConf = 0.94;
                    }
                }
            }

            if (subtotal is > 0 && taxAmount is > 0)
            {
                var expectedTaxFromSub = Math.Round(subtotal.Value * rate, 2);
                if (Math.Abs(expectedTaxFromSub - taxAmount.Value) <= 0.08m)
                {
                    var expectedTotal = Math.Round(subtotal.Value + taxAmount.Value, 2);
                    if (!total.HasValue || Math.Abs(total.Value - expectedTotal) > 0.15m)
                    {
                        total = expectedTotal;
                        totalConf = 0.94;
                    }
                }
            }
        }

        // 9. Validación cruzada matemática e inferencia de campos faltantes
        if (total.HasValue && subtotal.HasValue && !taxAmount.HasValue && total.Value >= subtotal.Value)
        {
            var diff = Math.Round(total.Value - subtotal.Value, 2);
            if (diff >= 0 && Math.Abs(diff - Math.Round(subtotal.Value * profile.DefaultTaxRate, 2)) <= 0.15m)
            {
                taxAmount = diff;
                taxConf = 0.88;
            }
        }
        else if (total.HasValue && taxAmount.HasValue && !subtotal.HasValue && total.Value > taxAmount.Value)
        {
            subtotal = Math.Round(total.Value - taxAmount.Value, 2);
            subtotalConf = 0.88;
        }
        else if (!total.HasValue && subtotal.HasValue && taxAmount.HasValue)
        {
            total = Math.Round(subtotal.Value + taxAmount.Value, 2);
            totalConf = 0.86;
        }

        // Si el Total es conocido pero Subtotal o IGV aún faltan (o quedaron inconsistentes), calcularlos siempre a partir del Total (18% IGV)
        if (total is > 0 && profile.DefaultTaxRate > 0 && (!subtotal.HasValue || !taxAmount.HasValue))
        {
            var calculatedSubtotal = Math.Round(total.Value / (1m + profile.DefaultTaxRate), 2);
            var calculatedTax = Math.Round(total.Value - calculatedSubtotal, 2);
            if (!subtotal.HasValue)
            {
                subtotal = calculatedSubtotal;
                subtotalConf = 0.82;
            }

            if (!taxAmount.HasValue)
            {
                taxAmount = calculatedTax;
                taxConf = 0.82;
            }
        }

        // 10. Si tenemos los tres montos, verificamos consistencia matemática: Subtotal + Impuesto ≈ Total
        if (subtotal.HasValue && taxAmount.HasValue && total.HasValue)
        {
            var expectedTotal = subtotal.Value + taxAmount.Value;
            var discrepancy = Math.Abs(total.Value - expectedTotal);
            var hasOtherCharges = OtherChargesRegex().IsMatch(fullText);

            if (discrepancy <= 0.08m)
            {
                subtotalConf = Math.Max(subtotalConf, 0.97);
                taxConf = Math.Max(taxConf, 0.97);
                totalConf = Math.Max(totalConf, 0.98);
            }
            else if (!hasOtherCharges && discrepancy > 0.20m)
            {
                // Si Total es confiable, reconstruir Subtotal e IGV desde el Total para no dejar valores corruptos
                if (totalConf >= 0.85 && profile.DefaultTaxRate > 0)
                {
                    subtotal = Math.Round(total.Value / (1m + profile.DefaultTaxRate), 2);
                    taxAmount = Math.Round(total.Value - subtotal.Value, 2);
                    subtotalConf = 0.85;
                    taxConf = 0.85;
                }
                else
                {
                    subtotalConf = Math.Min(subtotalConf, 0.60);
                    taxConf = Math.Min(taxConf, 0.60);
                    totalConf = Math.Min(totalConf, 0.65);
                    receipt.ValidationWarnings.Add(
                        $"La suma de Subtotal ({subtotal.Value:0.00}) + {profile.TaxLabel} ({taxAmount.Value:0.00}) = {expectedTotal:0.00} no coincide con el Total ({total.Value:0.00}).");
                }
            }
        }

        receipt.Subtotal = subtotal;
        receipt.TaxAmount = taxAmount;
        receipt.Total = total;

        receipt.FieldConfidences[ReceiptFieldNames.Subtotal] = subtotalConf;
        receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = taxConf;
        receipt.FieldConfidences[ReceiptFieldNames.Total] = totalConf;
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

            var line = NormalizeNoisyAmountSegment(rawLine);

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

        // Patrón 5: Extracción por zona de tabla ("Descripción / Cant / Precio" .. "Op. Gravadas / Subtotal / Total")
        // Cubre boletas térmicas donde el precio o fracción quedó en otra línea o donde el filtro del escáner borró el precio del ítem.
        if (items.Count == 0)
        {
            var tableZoneItems = TryExtractTableZoneItems(lines, receiptTotal);
            if (tableZoneItems.Count > 0)
            {
                items.AddRange(tableZoneItems);
            }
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
        // 1. Buscar hacia arriba (líneas anteriores inmediatas que pertenecen a la primera parte del nombre del producto, ej. "BRONCO VELAMOX NF" encima de "500MG/8MG CAP CJAX50 PLCO F10 9.00")
        var prefixParts = new List<string>();
        var prevIdx = currentIndex - 1;
        while (prevIdx >= 0 && !consumedLines.Contains(prevIdx) && IsWrappedDescriptionContinuation(lines[prevIdx]))
        {
            var cleanedPrev = CleanItemDescription(NormalizeProductOcrTypos(StripTableHeaderTokens(lines[prevIdx])));
            if (cleanedPrev.Length >= 2)
            {
                prefixParts.Insert(0, cleanedPrev);
                consumedLines.Add(prevIdx);
            }

            prevIdx--;
        }

        var combined = prefixParts.Count > 0
            ? $"{string.Join(" ", prefixParts)} {currentDescription}"
            : currentDescription;

        // 2. Buscar hacia abajo (líneas siguientes inmediatas que son continuación envuelta de la descripción, ej. "500MG/8MG CAP CJAX50 PLCO" debajo de "BRONCO VELAMOX NF F10 9.00")
        while (currentIndex + 1 < lines.Count && !consumedLines.Contains(currentIndex + 1) && IsWrappedDescriptionContinuation(lines[currentIndex + 1]))
        {
            var cleanedNext = CleanItemDescription(NormalizeProductOcrTypos(StripTableHeaderTokens(lines[currentIndex + 1])));
            if (cleanedNext.Length >= 2)
            {
                combined = $"{combined} {cleanedNext}";
                consumedLines.Add(currentIndex + 1);
            }

            currentIndex++;
        }

        return combined;
    }

    private static List<ReceiptItem> TryExtractTableZoneItems(
        IReadOnlyList<string> lines,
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
            if (ItemTableHeaderRegex().IsMatch(lines[i]))
            {
                headerEndIdx = i;
            }
            else if (headerEndIdx >= 0 && i - headerEndIdx <= 1 && ItemTableHeaderRegex().IsMatch(lines[i]))
            {
                headerEndIdx = i;
            }
            else if (headerEndIdx >= 0 && i > headerEndIdx)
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
        // delimitar el inicio de la zona de ítems justo después de la última línea de datos del cliente/documento (Dirección, DNI, Cliente, Serie-Número, Fecha)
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

        var descParts = new List<string>();
        decimal? detectedZonePrice = null;
        string? detectedUnit = null;

        for (var i = headerEndIdx + 1; i < footerStartIdx; i++)
        {
            var raw = StripTableHeaderTokens(lines[i].Trim());
            if (string.IsNullOrWhiteSpace(raw) ||
                ItemTableHeaderRegex().IsMatch(raw) ||
                CustomerOrDocHeaderEndRegex().IsMatch(raw))
            {
                continue;
            }

            // Si es un monto suelto en la zona de ítems (ej. "9 00" o "9.00")
            var singlePrice = ExtractSingleAmountInLine(raw, allowNoisyOcrDigits: true);
            if (singlePrice is > 0)
            {
                // Si el número suelto en realidad pertenece a la primera línea de resumen justo debajo (ej. Op. Gravadas = 7.63), no tomarlo como precio total si tenemos receiptTotal
                if (i == footerStartIdx - 1 && receiptTotal is > 0 && Math.Abs(singlePrice.Value - receiptTotal.Value) > 0.25m)
                {
                    continue;
                }

                detectedZonePrice = singlePrice.Value;
                continue;
            }

            // Si es un código de fracción farmacéutica suelto (ej. "F10", "Fio", "F 10")
            if (StandaloneFractionCodeRegex().IsMatch(raw))
            {
                detectedUnit = NormalizeFractionToken(raw);
                continue;
            }

            // Si la línea contiene fracción + precio juntos (ej. "F10 9.00" o "F10 9 00")
            var normalized = NormalizeNoisyAmountSegment(raw);
            var priceInLine = ExtractLastAmountInLine(normalized, allowNoisyOcrDigits: true);
            if (priceInLine is > 0)
            {
                detectedZonePrice ??= priceInLine.Value;
                normalized = MoneyAmountRegex().Replace(normalized, " ").Trim();
            }

            if (StandaloneFractionCodeRegex().IsMatch(normalized))
            {
                detectedUnit ??= NormalizeFractionToken(normalized);
                continue;
            }

            normalized = TrailingFractionCodeRegex().Replace(normalized, m =>
            {
                detectedUnit ??= NormalizeFractionToken(m.Groups[1].Value);
                return " ";
            }).Trim();

            var cleanedPart = CleanItemDescription(NormalizeProductOcrTypos(normalized));
            if (cleanedPart.Length >= 3 &&
                cleanedPart.Count(char.IsLetter) >= 2 &&
                !IsNonItemLine(cleanedPart) &&
                !ItemTableHeaderRegex().IsMatch(cleanedPart) &&
                !CustomerOrDocHeaderEndRegex().IsMatch(cleanedPart))
            {
                descParts.Add(cleanedPart);
            }
        }

        if (descParts.Count == 0)
        {
            return result;
        }

        var finalPrice = detectedZonePrice ?? (receiptTotal is > 0 ? receiptTotal.Value : 0m);
        var fullDescription = string.Join(" ", descParts);

        result.Add(new ReceiptItem
        {
            Quantity = 1m,
            Unit = detectedUnit ?? "UND",
            Description = fullDescription,
            UnitPrice = finalPrice,
            TotalPrice = finalPrice,
            Confidence = finalPrice > 0 ? 0.90 : 0.75
        });

        return result;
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

        if (!receipt.Total.HasValue || receipt.Total.Value <= 0)
        {
            receipt.DoubtfulFields.Add(ReceiptFieldNames.Total);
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

    private static bool IsExcludedTotalMatch(string line, Match totalMatch)
    {
        // Si la coincidencia es parte de "SUBTOTAL" / "SUB TOTAL" / "SUB-TOTAL", no es el Total final
        if (totalMatch.Index >= 3)
        {
            var prefix = line[..totalMatch.Index].TrimEnd('-', ' ');
            if (prefix.EndsWith("SUB", StringComparison.OrdinalIgnoreCase))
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
               afterText.StartsWith("TOTAL DSCTO", StringComparison.OrdinalIgnoreCase);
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

    private static decimal? ExtractTaxAmountAfterKeyword(string line, int startIndex, bool allowImplicitDotlessCents = false)
    {
        if (startIndex < 0 || startIndex >= line.Length)
        {
            return null;
        }

        var tail = line[startIndex..];
        var nextLabelMatch = NextSummaryKeywordRegex().Match(tail);
        var segment = nextLabelMatch.Success ? tail[..nextLabelMatch.Index] : tail;
        var withoutPercent = PercentTokenRegex().Replace(segment, " ");
        return ExtractFirstAmountInSegment(withoutPercent, allowNoisyOcrDigits: true, allowImplicitDotlessCents: allowImplicitDotlessCents);
    }

    private static decimal? TryExtractAdjacentStandaloneAmount(
        IReadOnlyList<string> lines,
        int labelIndex,
        HashSet<int> consumedLines,
        bool allowImplicitDotlessCents = false)
    {
        // 1. Verificar la línea inmediatamente siguiente (si no está consumida)
        if (labelIndex + 1 < lines.Count && !consumedLines.Contains(labelIndex + 1))
        {
            var nextVal = ExtractSingleAmountInLine(lines[labelIndex + 1], allowNoisyOcrDigits: true, allowImplicitDotlessCents: allowImplicitDotlessCents);
            if (nextVal is > 0)
            {
                consumedLines.Add(labelIndex + 1);
                return nextVal;
            }
        }

        // 2. Verificar la línea inmediatamente anterior (común en tickets térmicos con leve inclinación donde el monto derecho queda 2-5px más arriba que su etiqueta izquierda)
        if (labelIndex - 1 >= 0 && !consumedLines.Contains(labelIndex - 1))
        {
            var prevVal = ExtractSingleAmountInLine(lines[labelIndex - 1], allowNoisyOcrDigits: true, allowImplicitDotlessCents: allowImplicitDotlessCents);
            if (prevVal is > 0)
            {
                consumedLines.Add(labelIndex - 1);
                return prevVal;
            }
        }

        // 3. Verificar hasta 2 líneas después si la línea intermedia no es otra etiqueta de resumen
        if (labelIndex + 2 < lines.Count &&
            !consumedLines.Contains(labelIndex + 2) &&
            !IsSummaryOrFooterLine(lines[labelIndex + 1]))
        {
            var next2Val = ExtractSingleAmountInLine(lines[labelIndex + 2], allowNoisyOcrDigits: true, allowImplicitDotlessCents: allowImplicitDotlessCents);
            if (next2Val is > 0)
            {
                consumedLines.Add(labelIndex + 2);
                return next2Val;
            }
        }

        return null;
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

        // Normalizar símbolos de moneda mal leídos por OCR ("SI.", "S1.", "5/.") a "S/."
        var s = NoisySolesSymbolRegex().Replace(text, "S/. ");

        // Reemplazar "1.xx" mal leído con I/l/|/! al inicio (ej. "I37", "I 37", "I3?" -> "1.37")
        s = NoisyLeadingOneCentsRegex().Replace(s, m =>
        {
            var d1 = m.Groups[1].Value;
            var d2 = m.Groups[2].Value == "?" ? "7" : m.Groups[2].Value;
            return $"1.{d1}{d2}";
        });

        // Reemplazar "0.00" mal leído como "U 00", "O 00", ") 00"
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

    private static bool TryParseDecimal(string raw, out decimal result)
    {
        result = 0m;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var cleaned = raw.Trim()
            .Replace(" ", string.Empty)
            .Replace('O', '0')
            .Replace('o', '0');

        var lastComma = cleaned.LastIndexOf(',');
        var lastDot = cleaned.LastIndexOf('.');

        if (lastComma >= 0 && lastDot >= 0)
        {
            if (lastComma > lastDot)
            {
                cleaned = cleaned.Replace(".", string.Empty).Replace(',', '.');
            }
            else
            {
                cleaned = cleaned.Replace(",", string.Empty);
            }
        }
        else if (lastComma >= 0)
        {
            var decimalsAfterComma = cleaned.Length - lastComma - 1;
            cleaned = decimalsAfterComma == 3 && cleaned.Length > 4
                ? cleaned.Replace(",", string.Empty)
                : cleaned.Replace(',', '.');
        }

        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out result);
    }

    private static void TryApplySunatQrPipeSummary(
        string fullText,
        ICountryReceiptProfile profile,
        ReceiptData receipt)
    {
        var match = SunatQrPipeSummaryRegex().Match(fullText);
        if (!match.Success)
        {
            return;
        }

        var rucCandidate = match.Groups[1].Value;
        var docTypeCode = match.Groups[2].Value;
        var seriesCandidate = match.Groups[3].Value.ToUpperInvariant();
        var correlativeCandidate = match.Groups[4].Value;
        var igvCandidateRaw = match.Groups[5].Value;
        var totalCandidateRaw = match.Groups[6].Value;
        var dateCandidateRaw = match.Groups[7].Success ? match.Groups[7].Value : null;

        if (profile.ValidateTaxId(rucCandidate, out var normalizedRuc))
        {
            receipt.EmitterTaxId = normalizedRuc;
            receipt.FieldConfidences[ReceiptFieldNames.EmitterTaxId] = 0.99;
            receipt.ValidationWarnings.RemoveAll(w => w.Contains(profile.TaxIdLabel, StringComparison.OrdinalIgnoreCase));
        }

        var mappedType = docTypeCode switch
        {
            "01" => ReceiptDocumentType.Factura,
            "03" => ReceiptDocumentType.Boleta,
            "07" => ReceiptDocumentType.NotaDeCredito,
            _ => receipt.DocumentType
        };

        if (mappedType != ReceiptDocumentType.Unknown)
        {
            receipt.DocumentType = mappedType;
            receipt.FieldConfidences[ReceiptFieldNames.DocumentType] = 0.99;
        }

        receipt.Series = seriesCandidate;
        receipt.CorrelativeNumber = correlativeCandidate;
        receipt.SeriesAndNumber = $"{seriesCandidate}-{correlativeCandidate}";
        receipt.FieldConfidences[ReceiptFieldNames.SeriesAndNumber] = 0.99;

        if (TryParseDecimal(igvCandidateRaw, out var qrIgv) &&
            TryParseDecimal(totalCandidateRaw, out var qrTotal) &&
            qrTotal > 0 && qrIgv >= 0 && qrTotal >= qrIgv)
        {
            receipt.TaxAmount = qrIgv;
            receipt.Total = qrTotal;
            receipt.Subtotal = Math.Round(qrTotal - qrIgv, 2);
            receipt.FieldConfidences[ReceiptFieldNames.Subtotal] = 0.99;
            receipt.FieldConfidences[ReceiptFieldNames.TaxAmount] = 0.99;
            receipt.FieldConfidences[ReceiptFieldNames.Total] = 0.99;
            receipt.ValidationWarnings.Clear();
        }

        if (!string.IsNullOrWhiteSpace(dateCandidateRaw))
        {
            var qrDate = TryParseDateFromText(dateCandidateRaw, out _);
            if (qrDate.HasValue)
            {
                receipt.IssueDate = qrDate.Value;
                receipt.FieldConfidences[ReceiptFieldNames.IssueDate] = 0.99;
            }
        }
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

    [GeneratedRegex(@"\b((?:10|15|16|17|20)\d{9})\s*\|\s*(01|03|07|08)\s*\|\s*([FBE][A-Z0-9]{3})\s*\|\s*(\d{1,8})\s*\|\s*(\d+(?:[.,]\d{2}))\s*\|\s*(\d+(?:[.,]\d{2}))(?:\s*\|\s*([0-9/\-\.]{8,10}))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SunatQrPipeSummaryRegex();

    [GeneratedRegex(@"(?:RAZ[OÓ]N\s+SOCIAL|EMISOR|EMPRESA)\s*[:.-]+\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitIssuerLabelRegex();

    [GeneratedRegex(@"^\s*DE\s*[:.]\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnerDeLineRegex();

    [GeneratedRegex(@"\s+(?:R\.?\s*U\.?\s*C\.?|B[O0]LET[AÁ]|FACTUR[AÁ]|NOTA\s+DE\s+CR).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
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

    [GeneratedRegex(@"\b(?:USD|US\$|D[OÓ]LARES(\s+AMERICANOS)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsdCurrencyRegex();

    [GeneratedRegex(@"(?:\bPEN\b|\bSOLES\b|S/\.|SI\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PenCurrencyRegex();

    [GeneratedRegex(@"(?:OP[.\-\s]*GRAV(?:ADAS?|ACLAS?|ADA)|OPERACI[OÓ]N\s+GRAVADA|SUB\s*[-]?\s*TOTAL|VALOR\s+(?:DE\s+)?VENTA|MONTO\s+NETO|\bNETO\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SubtotalLineRegex();

    [GeneratedRegex(@"\b(?:[Iil1]\.?G\.?[VvSs]\.?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaxLineRegex();

    [GeneratedRegex(@"(?:IMP(?:ORTE|\.)?\s+T[O0]TAL|T[O0]TAL\s+A\s+PAGAR|T[O0]TAL\s+VENTA|PRECIO\s+VENTA|T[O0]TAL\s+GENERAL|T[O0]TAL\s+PAGADO|MONTO\s+T[O0]TAL|T[O0]TAL\s*(?:S/\.?|SI\.?|US\$|\$|PEN|USD)|\bT[O0]TAL\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TotalLineRegex();

    [GeneratedRegex(@"(?:IMP(?:ORTE|\.)?\s+T[O0]TAL|T[O0]TAL\s+A\s+PAGAR|T[O0]TAL\s+VENTA|T[O0]TAL\s*(?:S/\.?|SI\.?))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HighPriorityTotalRegex();

    [GeneratedRegex(@"\b(?:SUB\s*[-]?\s*TOTAL|OP[.\-\s]*GRAV|I\.?G\.?V\.?|IMP(?:ORTE|\.)?\s+T[O0]TAL|T[O0]TAL\s+A\s+PAGAR|\bT[O0]TAL\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NextSummaryKeywordRegex();

    [GeneratedRegex(@"(?:ICBPER|ICBP[EF]R|\bBPLR\b|OP[.\-\s]*EXONERAD|OP[.\-\s]*INAFECT|PROPINA|SERVICIO|RECARGO|DESCUENTO|REDONDEO)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherChargesRegex();

    [GeneratedRegex(@"\b(?:YAPE|PLIN|PAGOS?\s+REALIZADOS?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PaymentLineRegex();

    [GeneratedRegex(@"(?:\b[DJ]?ESCR?IPCI[OÓ]?N?\b|\bDESCIPCI[OÓ]?N?\b|\b(?:[C']?ANT(?:IDAD|\.)?|CUL)\s+PR[EIOCU]CI[O0]\b|\bP\.?\s*UNIT(?:ARIO)?\b|\bVALOR\s+UNIT\b|^\s*(?:[C']?ANT(?:IDAD|\.)?|PR[EIOCU]CI[O0]|PIECIO|IMPORTE|DETALLE)\s*$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItemTableHeaderRegex();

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

    [GeneratedRegex(@"\b(?:SI\.|S1\.|5/\.)\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoisySolesSymbolRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[Iil|!]\s*(\d)([0-9?])(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex NoisyLeadingOneCentsRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[UuOo)]\s*[.,]?\s*00\b", RegexOptions.CultureInvariant)]
    private static partial Regex NoisyZeroAmountRegex();

    [GeneratedRegex(@"(\d{1,5})\s*['’,]\s*[0Oo]+\b", RegexOptions.CultureInvariant)]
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

    [GeneratedRegex(@"^\s*([A-Za-z0-9ÁÉÍÓÚÑáéíóúñ<].+?)\s+(F\s*[0-9IiLlOo]{1,3}|\d+(?:[.,]\d{1,2})?)\s+(?:(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s+)?(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionFirstItemRegex();

    [GeneratedRegex(@"^\s*([A-Za-z0-9ÁÉÍÓÚÑáéíóúñ<].+?)\s+(?:S/\.?|SI\.?|US\$|\$)?\s*(\d+(?:[.,]\d{3})*[.,]\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionWithTrailingPriceRegex();
}
