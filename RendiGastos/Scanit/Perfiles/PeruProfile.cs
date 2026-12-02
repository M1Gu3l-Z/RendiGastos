using System.Text;
using System.Text.RegularExpressions;
using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Perfiles;

/// <summary>
/// Perfil fiscal por defecto para comprobantes electrónicos y físicos de Perú (SUNAT).
/// Soporta RUC (11 dígitos con validación módulo 11), IGV (18%), Soles (PEN / S/) y Dólares (USD / US$).
/// </summary>
public sealed partial class PeruProfile : ICountryReceiptProfile
{
    private static readonly int[] RucWeights = [5, 4, 3, 2, 7, 6, 5, 4, 3, 2];

    private static readonly string[] CustomerSectionKeywords =
    [
        "CLIENTE:",
        "SEÑOR(ES)",
        "SENOR(ES)",
        "SEÑOR (ES)",
        "SENOR (ES)",
        "SEÑORES:",
        "ADQUIRIENTE",
        "DENOMINACION DEL CLIENTE",
        "RAZON SOCIAL CLIENTE",
        "RUC CLIENTE",
        "D.I.:"
    ];

    private static readonly string[] PrinterFooterKeywords =
    [
        "IMPRESIONES",
        "IMPRENTA",
        "GRAFIC",
        "GRÁFIC",
        "AUTORIZADO",
        "N° AUT",
        "Nº AUT",
        "N'AUT",
        "F.I.",
        "DEL 0"
    ];

    /// <inheritdoc />
    public string CountryCode => "PE";

    /// <inheritdoc />
    public string CountryName => "Perú";

    /// <inheritdoc />
    public string TaxIdLabel => "RUC";

    /// <inheritdoc />
    public string TaxLabel => "IGV";

    /// <inheritdoc />
    public decimal DefaultTaxRate => 0.18m;

    /// <inheritdoc />
    public string DefaultCurrency => "PEN";

    /// <inheritdoc />
    public string DefaultCurrencySymbol => "S/";

    /// <inheritdoc />
    public bool ValidateTaxId(string? rawTaxId, out string normalizedTaxId)
    {
        normalizedTaxId = string.Empty;
        if (string.IsNullOrWhiteSpace(rawTaxId))
        {
            return false;
        }

        var digits = NormalizeOcrDigits(rawTaxId, allowWildcardForCorruptedChar: true);
        if (digits.Length != 11)
        {
            digits = NormalizeOcrDigits(rawTaxId, allowWildcardForCorruptedChar: false);
            if (digits.Length != 11)
            {
                return false;
            }
        }

        // Prefijos válidos SUNAT: 10 (persona natural), 15, 16, 17, 20 (persona jurídica)
        var prefix = digits[..2];
        if (prefix is not ("10" or "15" or "16" or "17" or "20"))
        {
            return false;
        }

        // Si exactamente 1 dígito intermedio fue corrompido por el OCR (ej. "20N84204439" -> "20?84204439"),
        // el módulo 11 de SUNAT permite reconstruir de forma única el dígito faltante.
        var wildcardCount = digits.Count(c => c == '?');
        if (wildcardCount == 1)
        {
            var idx = digits.IndexOf('?');
            for (var candidateDigit = '0'; candidateDigit <= '9'; candidateDigit++)
            {
                var candidate = digits[..idx] + candidateDigit + digits[(idx + 1)..];
                if (MatchesModulo11Checksum(candidate))
                {
                    normalizedTaxId = candidate;
                    return true;
                }
            }

            return false;
        }

        if (wildcardCount > 1)
        {
            return false;
        }

        normalizedTaxId = digits;
        return MatchesModulo11Checksum(digits);
    }

    private static bool MatchesModulo11Checksum(string digits)
    {
        var sum = 0;
        for (var i = 0; i < 10; i++)
        {
            sum += (digits[i] - '0') * RucWeights[i];
        }

        var remainder = 11 - (sum % 11);
        var checkDigit = remainder switch
        {
            10 => 0,
            11 => 1,
            _ => remainder
        };

        return (digits[10] - '0') == checkDigit;
    }

    /// <summary>
    /// Devuelve la clasificación oficial SUNAT del contribuyente peruano según el prefijo de su RUC
    /// (<c>10</c>=Persona Natural, <c>20</c>=Persona Jurídica, <c>15/16/17</c>=Registro Especial) tras validar Módulo 11.
    /// </summary>
    /// <param name="rawTaxId">Texto del RUC a evaluar.</param>
    /// <returns>Descripción del tipo de contribuyente o indicación de RUC inválido.</returns>
    public string GetTaxpayerTypeDescription(string? rawTaxId)
    {
        if (string.IsNullOrWhiteSpace(rawTaxId))
        {
            return "Sin RUC";
        }

        if (!ValidateTaxId(rawTaxId, out var normalized))
        {
            return "RUC inválido (falló Módulo 11 SUNAT)";
        }

        return normalized[..2] switch
        {
            "20" => "Persona Jurídica (RUC 20 válido)",
            "10" => "Persona Natural con Negocio (RUC 10 válido)",
            "15" or "16" or "17" => $"Sujeto Especial SUNAT (RUC {normalized[..2]} válido)",
            _ => "RUC válido"
        };
    }

    /// <inheritdoc />
    public ReceiptDocumentType DetectDocumentType(string fullText, IReadOnlyList<string> lines, out double confidence)
    {
        confidence = 0.0;
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return ReceiptDocumentType.Unknown;
        }

        // 1. Priorizar el bloque de encabezado (antes de datos del cliente, tabla de ítems o resumen)
        // para evitar que una descripción comercial (ej. "SERVICIO DE HONORARIOS LEGALES" en una factura)
        // distorsione la clasificación documental.
        var headerLines = ExtractHeaderLines(lines);
        if (headerLines.Count > 0)
        {
            var headerText = string.Join(" ", headerLines);
            var headerDetected = TryDetectExplicitDocumentType(headerText, out var headerConf);
            if (headerDetected != ReceiptDocumentType.Unknown)
            {
                confidence = headerConf;
                return headerDetected;
            }
        }

        // 2. Búsqueda explícita en el texto completo (normalizando saltos de línea y espacios irregulares)
        // sin permitir que palabras sueltas como "HONORARIOS" en descripciones clasifiquen el comprobante.
        var normalizedFullText = NormalizeWhitespaceForClassification(fullText);
        var fullDetected = TryDetectExplicitDocumentType(normalizedFullText, out var fullConf);
        if (fullDetected != ReceiptDocumentType.Unknown)
        {
            confidence = fullConf;
            return fullDetected;
        }

        // 3. Inferencia prudente por prefijo inequívoco de serie electrónica (excluyendo E001/E###,
        // ya que en SUNAT SEE-SOL la serie E001 se emite tanto para Facturas Electrónicas como para
        // Recibos por Honorarios Electrónicos y por sí sola no determina el tipo documental).
        var seriesMatch = ElectronicSeriesRegex().Match(fullText);
        if (seriesMatch.Success)
        {
            var series = NormalizeSeriesCode(seriesMatch.Groups[1].Value);
            if (series.StartsWith("FC", StringComparison.Ordinal) || series.StartsWith("BC", StringComparison.Ordinal))
            {
                confidence = 0.84;
                return ReceiptDocumentType.NotaDeCredito;
            }

            if (series.StartsWith('F'))
            {
                confidence = 0.86;
                return ReceiptDocumentType.Factura;
            }

            if (series.StartsWith('B') || series.Equals("EB01", StringComparison.Ordinal))
            {
                confidence = 0.86;
                return ReceiptDocumentType.Boleta;
            }
        }

        // 4. Series físicas o de ticket explícitas (T### -> Ticket; 0### solo si no tiene estructura ambigua)
        var physicalMatch = PhysicalOrTicketSeriesRegex().Match(fullText);
        if (physicalMatch.Success)
        {
            var physicalSeries = NormalizePhysicalSeries(physicalMatch.Groups[1].Value);
            if (physicalSeries.StartsWith('T'))
            {
                confidence = 0.82;
                return ReceiptDocumentType.Ticket;
            }

            if (!fullText.Contains("I.G.V", StringComparison.OrdinalIgnoreCase) &&
                !fullText.Contains("OP. GRAVADA", StringComparison.OrdinalIgnoreCase) &&
                !fullText.Contains("HONORARIOS", StringComparison.OrdinalIgnoreCase))
            {
                confidence = 0.78;
                return ReceiptDocumentType.Boleta;
            }
        }

        return ReceiptDocumentType.Unknown;
    }

    private static List<string> ExtractHeaderLines(IReadOnlyList<string> lines)
    {
        var result = new List<string>();
        var limit = Math.Min(lines.Count, 12);
        for (var i = 0; i < limit; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (i > 1 && (IsCustomerSectionLine(line) || DocumentBodyStartRegex().IsMatch(line)))
            {
                break;
            }

            result.Add(line.Trim());
        }

        return result;
    }

    private static string NormalizeWhitespaceForClassification(string text) =>
        Regex.Replace(text, @"\s+", " ").Trim();

    private static ReceiptDocumentType TryDetectExplicitDocumentType(string text, out double confidence)
    {
        confidence = 0.0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return ReceiptDocumentType.Unknown;
        }

        if (NotaCreditoRegex().IsMatch(text))
        {
            confidence = 0.96;
            return ReceiptDocumentType.NotaDeCredito;
        }

        if (ReciboHonorariosRegex().IsMatch(text))
        {
            confidence = 0.96;
            return ReceiptDocumentType.ReciboPorHonorarios;
        }

        if (FacturaRegex().IsMatch(text))
        {
            confidence = 0.96;
            return ReceiptDocumentType.Factura;
        }

        if (BoletaRegex().IsMatch(text))
        {
            confidence = 0.96;
            return ReceiptDocumentType.Boleta;
        }

        if (TicketRegex().IsMatch(text))
        {
            confidence = 0.88;
            return ReceiptDocumentType.Ticket;
        }

        return ReceiptDocumentType.Unknown;
    }

    /// <inheritdoc />
    public string? ExtractEmitterTaxId(string fullText, IReadOnlyList<string> lines, out double confidence)
    {
        confidence = 0.0;
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return null;
        }

        string? fallbackInvalidChecksumCandidate = null;
        string? printerFooterRucCandidate = null;

        // 1. Buscar línea por línea priorizando el encabezado (antes de datos del cliente y pie de imprenta)
        var inCustomerSection = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (i > 1 && IsCustomerSectionLine(line))
            {
                inCustomerSection = true;
            }

            var isPrinterLine = IsPrinterFooterContext(lines, i);

            // 1a. RUC con etiqueta explícita en la misma línea (ej. "R.U.C. 10072486892" o "RUC N°: 20100 070970")
            foreach (Match labeledMatch in LabeledRucRegex().Matches(line))
            {
                var rawCandidate = labeledMatch.Groups[1].Value;
                if (ValidateTaxId(rawCandidate, out var validRuc))
                {
                    if (isPrinterLine)
                    {
                        printerFooterRucCandidate ??= validRuc;
                        continue;
                    }

                    confidence = !inCustomerSection ? 0.98 : 0.88;
                    return validRuc;
                }

                if (!string.IsNullOrEmpty(validRuc) && !isPrinterLine && fallbackInvalidChecksumCandidate is null)
                {
                    fallbackInvalidChecksumCandidate = validRuc;
                }
            }

            // 1b. Si la línea tiene "R.U.C." o "RUC" pero el número está en la línea siguiente (recuadro partido)
            if (!isPrinterLine && StandaloneRucLabelOnlyRegex().IsMatch(line) && i + 1 < lines.Count)
            {
                for (var offset = 1; offset <= 2 && i + offset < lines.Count; offset++)
                {
                    foreach (Match nextLineMatch in Loose11DigitsRegex().Matches(lines[i + offset]))
                    {
                        if (ValidateTaxId(nextLineMatch.Groups[1].Value, out var validNextRuc))
                        {
                            confidence = 0.95;
                            return validNextRuc;
                        }
                    }
                }
            }

            // 1c. RUC de 11 dígitos sin etiqueta en la línea
            if (!inCustomerSection)
            {
                foreach (Match standalone in StandaloneRucRegex().Matches(line))
                {
                    var rawCandidate = standalone.Groups[1].Value;
                    if (ValidateTaxId(rawCandidate, out var validRuc))
                    {
                        if (isPrinterLine)
                        {
                            printerFooterRucCandidate ??= validRuc;
                            continue;
                        }

                        confidence = i < 10 ? 0.94 : 0.85;
                        return validRuc;
                    }

                    if (!string.IsNullOrEmpty(validRuc) && !isPrinterLine && fallbackInvalidChecksumCandidate is null)
                    {
                        fallbackInvalidChecksumCandidate = validRuc;
                    }
                }
            }
        }

        // 2. Búsqueda global en texto completo si hubo saltos de línea entre "RUC" y el número
        foreach (Match globalMatch in LabeledRucRegex().Matches(fullText))
        {
            var candidate = globalMatch.Groups[1].Value;
            if (ValidateTaxId(candidate, out var validRuc))
            {
                confidence = 0.92;
                return validRuc;
            }

            if (!string.IsNullOrEmpty(validRuc))
            {
                fallbackInvalidChecksumCandidate ??= validRuc;
            }
        }

        // 3. Si encontramos un RUC del emisor cuyo dígito verificador falló por ruido OCR, devolverlo con baja confianza
        if (fallbackInvalidChecksumCandidate is not null)
        {
            confidence = 0.55;
            return fallbackInvalidChecksumCandidate;
        }

        // 4. Último recurso: si solo se detectó un RUC en la parte inferior
        if (printerFooterRucCandidate is not null)
        {
            confidence = 0.60;
            return printerFooterRucCandidate;
        }

        return null;
    }

    /// <inheritdoc />
    public string? ExtractSeriesAndNumber(
        string fullText,
        IReadOnlyList<string> lines,
        ReceiptDocumentType documentType,
        out string? series,
        out string? correlativeNumber,
        out double confidence)
    {
        series = null;
        correlativeNumber = null;
        confidence = 0.0;

        if (string.IsNullOrWhiteSpace(fullText))
        {
            return null;
        }

        // 1. Buscar serie electrónica en líneas (excluyendo pie de imprenta): F001-00001234, B001 - N° 123, EB01-456, E001-789, FC01-12
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (IsPrinterFooterContext(lines, i))
            {
                continue;
            }

            var eMatch = ElectronicSeriesRegex().Match(line);
            if (eMatch.Success)
            {
                var candidateSeries = NormalizeSeriesCode(eMatch.Groups[1].Value);
                var candidateCorrelative = NormalizeCorrelative(eMatch.Groups[2].Value);
                if (IsValidElectronicSeries(candidateSeries) && candidateCorrelative.Length >= 1)
                {
                    series = candidateSeries;
                    correlativeNumber = candidateCorrelative;
                    confidence = 0.97;
                    return $"{series}-{correlativeNumber}";
                }
            }
        }

        // 2. Formato con Serie y Número separados: "SERIE: B001 NUMERO: 000456" (excluyendo "Serie: 0001 del 0301 al 0800" de imprenta)
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (IsPrinterFooterContext(lines, i) || PrinterSeriesRangeRegex().IsMatch(line))
            {
                continue;
            }

            var separatedMatch = SeparatedSeriesAndNumberRegex().Match(line);
            if (separatedMatch.Success)
            {
                series = NormalizeSeriesCode(separatedMatch.Groups[1].Value);
                correlativeNumber = NormalizeCorrelative(separatedMatch.Groups[2].Value);
                confidence = 0.92;
                return $"{series}-{correlativeNumber}";
            }
        }

        // 3. Formato físico o ticket en la misma línea: "001 - N° 0000418", "001: Ne 0000418", "0001-0045123", "T001-000987"
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (IsPrinterFooterContext(lines, i) || PrinterSeriesRangeRegex().IsMatch(line) || PhoneOrAddressNoiseRegex().IsMatch(line))
            {
                continue;
            }

            var physicalMatch = PhysicalOrTicketSeriesRegex().Match(line);
            if (physicalMatch.Success)
            {
                series = NormalizePhysicalSeries(physicalMatch.Groups[1].Value);
                correlativeNumber = NormalizeCorrelative(physicalMatch.Groups[2].Value);
                confidence = 0.92;
                return $"{series}-{correlativeNumber}";
            }
        }

        // 4. Formato físico partido en dos líneas cercanas en el encabezado (ej. línea A = "001-" y línea B = "Ne 0000418" / "N° 0000418")
        string? standalonePhysicalSeries = null;
        string? standaloneCorrelative = null;
        var headerLimit = Math.Min(lines.Count, 14);
        for (var i = 0; i < headerLimit; i++)
        {
            var line = lines[i].Trim();
            if (IsPrinterFooterContext(lines, i) || PrinterSeriesRangeRegex().IsMatch(line))
            {
                continue;
            }

            if (standalonePhysicalSeries is null)
            {
                var sMatch = StandalonePhysicalSeriesPrefixRegex().Match(line);
                if (sMatch.Success)
                {
                    standalonePhysicalSeries = NormalizePhysicalSeries(sMatch.Groups[1].Value);
                }
            }

            if (standaloneCorrelative is null && !line.Contains("Nro.", StringComparison.OrdinalIgnoreCase))
            {
                var cMatch = StandaloneCorrelativeWithNroRegex().Match(line);
                if (cMatch.Success)
                {
                    standaloneCorrelative = NormalizeCorrelative(cMatch.Groups[1].Value);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(standaloneCorrelative))
        {
            series = !string.IsNullOrWhiteSpace(standalonePhysicalSeries) ? standalonePhysicalSeries : "001";
            correlativeNumber = standaloneCorrelative;
            confidence = !string.IsNullOrWhiteSpace(standalonePhysicalSeries) ? 0.90 : 0.78;
            return $"{series}-{correlativeNumber}";
        }

        return null;
    }

    private static bool IsCustomerSectionLine(string line)
    {
        foreach (var keyword in CustomerSectionKeywords)
        {
            if (line.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPrinterFooterContext(IReadOnlyList<string> lines, int index)
    {
        var start = Math.Max(0, index - 1);
        var end = Math.Min(lines.Count - 1, index + 1);
        for (var i = start; i <= end; i++)
        {
            var text = lines[i];
            foreach (var kw in PrinterFooterKeywords)
            {
                if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string NormalizeOcrDigits(string raw, bool allowWildcardForCorruptedChar = false)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsDigit(ch))
            {
                sb.Append(ch);
            }
            else
            {
                switch (ch)
                {
                    case 'O' or 'o' or 'Q' or 'D':
                        sb.Append('0');
                        break;
                    case 'I' or 'l' or '|' or '!':
                        sb.Append('1');
                        break;
                    case 'Z' or 'z':
                        sb.Append('2');
                        break;
                    case 'A':
                        sb.Append('4');
                        break;
                    case 'S' or 's':
                        sb.Append('5');
                        break;
                    case 'G':
                        sb.Append('6');
                        break;
                    case 'B':
                        sb.Append('8');
                        break;
                    default:
                        if (allowWildcardForCorruptedChar && char.IsLetter(ch))
                        {
                            sb.Append('?');
                        }
                        break;
                }
            }
        }

        return sb.ToString();
    }

    private static bool IsValidElectronicSeries(string normalizedSeries)
    {
        if (normalizedSeries.Length != 4)
        {
            return false;
        }

        // Debe comenzar con F, B o E y terminar con al menos 2 dígitos (ej. F001, B001, EB01, E001, FC01, BC01, FA01, BA01)
        return normalizedSeries[0] is 'F' or 'B' or 'E' &&
               char.IsDigit(normalizedSeries[2]) &&
               char.IsDigit(normalizedSeries[3]);
    }

    private static string NormalizeSeriesCode(string rawSeries)
    {
        var upper = rawSeries.Trim().ToUpperInvariant();
        if (upper.Length <= 1)
        {
            return upper;
        }

        var chars = upper.ToCharArray();
        for (var i = 1; i < chars.Length; i++)
        {
            chars[i] = chars[i] switch
            {
                'O' or 'Q' or 'D' => '0',
                'I' or 'L' or '|' => '1',
                'Z' => '2',
                'S' => '5',
                _ => chars[i]
            };
        }

        return new string(chars);
    }

    private static string NormalizePhysicalSeries(string rawSeries)
    {
        var upper = rawSeries.Trim().ToUpperInvariant();
        var chars = upper.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (i == 0 && chars[i] == 'T')
            {
                continue;
            }

            chars[i] = chars[i] switch
            {
                'O' or 'Q' or 'D' => '0',
                'I' or 'L' or '|' => '1',
                _ => chars[i]
            };
        }

        return new string(chars);
    }

    private static string NormalizeCorrelative(string rawNumber) =>
        NormalizeOcrDigits(rawNumber);

    [GeneratedRegex(@"N[O0]TA\s+DE\s+CR[EÉÈË]DIT[O0](\s+ELECTR[OÓ0]NICA)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotaCreditoRegex();

    [GeneratedRegex(@"\bRECIB[O0]\s+(?:P[O0]R|DE)\s+H[O0]N[O0]RARI[O0]S(?:\s+ELECTR[OÓ0]NIC[O0])?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReciboHonorariosRegex();

    [GeneratedRegex(@"\bF[AÁ4]CTUR[AÁ](\s+ELECTR[OÓ0]NICA|\s+DE\s+VENTA)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FacturaRegex();

    [GeneratedRegex(@"B[O0]L\s*[EÉÈË]?\s*[TI1L]?\s*[AÁÀÄ](\s+DE\s+VEN\s*[TI1L]?\s*A)?(\s+ELECTR[OÓ0]NICA)?|B[O0]L.{1,5}VE.{1,4}TA", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BoletaRegex();

    [GeneratedRegex(@"\bTICKET(\s+DE\s+VENTA|\s+M[AÁ]QUINA\s+REGISTRADORA)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TicketRegex();

    [GeneratedRegex(@"\b(?:CANT(?:IDAD|\.)?\s+DESCRIPCI[OÓ]N|DESCRIPCI[OÓ]N\s+CANT|OP\.?\s*GRAVAD|SUB\s*[-]?\s*TOTAL|IMPORTE\s+TOTAL|TOTAL\s+A\s+PAGAR|TOTAL\s+NETO)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocumentBodyStartRegex();

    [GeneratedRegex(@"(?:R\.?\s*[UÚI1]?\.?\s*C\.?|Rt\.?)\s*(?:N[°ºoer.]*|NRO\.?|NUM\.?)?\s*[:#.-]*\s*((?:1[0567]|20)(?:[\s-]*[\dA-Za-z|!]){9})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabeledRucRegex();

    [GeneratedRegex(@"^\s*R\.?\s*[UÚI1]?\.?\s*C\.?\s*(?:N[°ºoer.]*|NRO\.?)?\s*[:#.-]*\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneRucLabelOnlyRegex();

    [GeneratedRegex(@"\b((?:1[0567]|20)(?:[\s-]*[\dOoQDIl|!ZzSsGB]){9})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Loose11DigitsRegex();

    [GeneratedRegex(@"\b((?:10|15|16|17|20)[\dA-Za-z|!]{9})\b", RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneRucRegex();

    [GeneratedRegex(@"\b([FBE][A-Z0-9OIl]{3})\s*[-–—:/\s]\s*(?:N[°ºoer?']*\.?\s*[:#.-]*\s*)?(\d[\dOoIl]{2,9})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ElectronicSeriesRegex();

    [GeneratedRegex(@"SERIE\s*[:#.-]*\s*([A-Z0-9]{3,4})\s+.*?(?:N[UÚ]MERO|NRO|CORRELATIVO|N[°ºoer?'])\s*[:#.-]*\s*(\d[\dOoIl]{2,9})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeparatedSeriesAndNumberRegex();

    [GeneratedRegex(@"\b(T\d{2,3}|0[\dOoIl]{2,3})\s*[-–—:.\s]+\s*(?:N[°ºoer?']*\.?\s*[:#.-]*\s*)?(\d[\dOoIl]{4,9})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PhysicalOrTicketSeriesRegex();

    [GeneratedRegex(@"\b(0[\dOoIl]{2,3})\s*[-–—:]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandalonePhysicalSeriesPrefixRegex();

    [GeneratedRegex(@"(?:^|\s)(?:N[°ºoer?']+|NRO\.?)\s*[:#.-]*\s*(0\d[\dOoIl]{4,8})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneCorrelativeWithNroRegex();

    [GeneratedRegex(@"SERIE\s*[:.]?\s*\d{3,4}\s+DEL\s+\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrinterSeriesRangeRegex();

    [GeneratedRegex(@"\b(?:TELF|TELEF|CEL\.?|AV\.|JR\.|CALLE)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PhoneOrAddressNoiseRegex();
}
