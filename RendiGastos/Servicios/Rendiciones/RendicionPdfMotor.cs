using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace RendiGastos.Servicios.Rendiciones;

public sealed record FilaGastoPdf(
    int Correlativo,
    DateTime Fecha,
    DateTime? FechaComprobante,
    string Categoria,
    string Descripcion,
    string Proveedor,
    string RucEmisor,
    string TipoComprobante,
    string SerieNumero,
    string MonedaCodigo,
    string SimboloMoneda,
    decimal MontoTotalGasto,
    string TextoSubtotal,
    string TextoIgv,
    string TextoTotal,
    bool DesgloseRequiereRevision,
    string ReferenciaAnexo,
    string? ItemsResumen);

public sealed record ResumenMonedaPdf(
    string MonedaCodigo,
    string EtiquetaMoneda,
    string SimboloMoneda,
    int CantidadGastos,
    decimal TotalReal,
    string TextoSubtotalResumen,
    string TextoIgvResumen,
    string? NotaTributaria);

public sealed record AnexoPdfItem(
    int NumeroAnexo,
    int CorrelativoGasto,
    string DescripcionGasto,
    DateTime FechaGasto,
    DateTime? FechaComprobante,
    string TipoYNumeroComprobante,
    string ImporteFormateado,
    EstadoAnexoPdf Estado,
    string NotaEstado,
    IReadOnlyList<SegmentoImagenPdf> Segmentos);

public sealed record DocumentoRendicionPdfDatos(
    string CodigoRendicion,
    string TituloRendicion,
    string DescripcionRendicion,
    string EstadoRealEtiqueta,
    string EstadoCrudo,
    DateTime FechaCreacion,
    DateTime? FechaEnvio,
    DateTime FechaGeneracion,
    string NombreTrabajador,
    string? CorreoTrabajador,
    string PeriodoGastos,
    string EtiquetaMonedaGeneral,
    int CantidadGastos,
    bool EsMultimonedaHistorico,
    bool TieneDocumentacionIncompleta,
    IReadOnlyList<FilaGastoPdf> FilasGastos,
    IReadOnlyList<ResumenMonedaPdf> ResumenesPorMoneda,
    IReadOnlyList<AnexoPdfItem> Anexos,
    bool IncluirDetalleProductos = false,
    TipoDocumentoPdf TipoDocumento = TipoDocumentoPdf.Preliminar,
    string TituloDocumento = "INFORME PRELIMINAR DE RENDICIÓN DE GASTOS",
    string? SubtituloIdentificacion = null,
    string? NotaDocumental = null,
    string EncabezadoRecurrente = "INFORME PRELIMINAR");

/// <summary>
/// Motor PDF 1.4 corporativo multiplataforma (sin dependencias NuGet).
/// Genera informes administrativos A4 verticales para INTAI S.A.C. con tipografía Helvetica WinAnsi
/// (soporte completo de español), compresión FlateDecode, tablas multipágina con encabezado repetido,
/// numeración "Página X de Y", resumen financiero, referencia a comprobantes digitales y bloque de firmas.
/// </summary>
public sealed class RendicionPdfMotor
{
    private const double PageWidth = 595.28;
    private const double PageHeight = 841.89;
    private const double MarginX = 36.0;
    private const double MarginTop = 28.0;
    private const double MarginBottom = 38.0;
    private const double ContentWidth = PageWidth - MarginX * 2.0; // 523.28 pt
    private const double MaxBodyY = PageHeight - MarginBottom;

    // Paleta corporativa INTAI S.A.C.
    private static readonly PdfColor AzulPrincipal = new(0x12, 0x4B, 0x63);
    private static readonly PdfColor AzulSecundario = new(0x16, 0x86, 0xA3);
    private static readonly PdfColor TextoOscuro = new(0x15, 0x34, 0x5B);
    private static readonly PdfColor TextoGris = new(0x5C, 0x76, 0x8D);
    private static readonly PdfColor FondoClaro = new(0xF4, 0xF8, 0xFB);
    private static readonly PdfColor FondoItems = new(0xF8, 0xFB, 0xFD);
    private static readonly PdfColor FondoCeleste = new(0xEA, 0xF5, 0xFB);
    private static readonly PdfColor BordeSuave = new(0xD2, 0xE2, 0xEC);

    private static readonly Regex RegexItemConImporte = new(
        @"^(?<desc>.+?)\s*\((?<monto>(?:S/|US\$|\$|PEN|USD)\s*[+-]?[0-9]+(?:,[0-9]{3})*(?:\.[0-9]{2})?)\)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex RegexNumeroImporte = new(
        @"(?<num>[+-]?[0-9]+(?:,[0-9]{3})*(?:\.[0-9]{2})?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RegexLineaResumenComoProducto = new(
        @"\b(sub\s*total|tot[au]l|tolul|redonde[o0]|vuelto|icbper|op\.?\s*grav\w*|op\.?\s*exoner\w*|total\s+a\s+pagar|importe\s+total)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex RegexRuidoOcrProducto = new(
        @"(?:(?<=[a-z]{3})0\b|\b[A-Z]+I[0-9]{2,}|[0-9]/[A-Z]{4,}|\bS00MG\b|\bCAJXI0\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public const string TextoAdvertenciaProductosOcr =
        "Detalle de productos registrado mediante OCR. Contiene información que requiere contrastarse con el comprobante original.";

    public const string TextoReferenciaComprobantesDigitales =
        "Los comprobantes digitales asociados a esta rendición se conservan individualmente en RendiGastos y están disponibles para su consulta y verificación.";

    internal sealed record ItemProductoPdf(
        string Descripcion,
        string? Importe,
        decimal? MontoNumerico = null,
        bool EsImporteCeroAmbiguo = false);

    private static decimal? ExtraerMontoNumerico(string? textoMonto)
    {
        if (string.IsNullOrWhiteSpace(textoMonto))
            return null;

        var m = RegexNumeroImporte.Match(textoMonto);
        if (!m.Success)
            return null;

        string crudo = m.Groups["num"].Value.Replace(",", string.Empty, StringComparison.Ordinal);
        return decimal.TryParse(crudo, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;
    }

    private static ItemProductoPdf ConstruirItemProducto(string descripcion, string? importeTexto)
    {
        decimal? montoNum = ExtraerMontoNumerico(importeTexto);
        bool esCeroAmbiguo = montoNum.HasValue && montoNum.Value == 0m;
        return new ItemProductoPdf(descripcion, importeTexto, montoNum, esCeroAmbiguo);
    }

    internal static (bool EsListaEstructurada, IReadOnlyList<ItemProductoPdf> Items) ParsearItemsRegistrados(string? itemsResumen)
    {
        if (string.IsNullOrWhiteSpace(itemsResumen))
            return (false, Array.Empty<ItemProductoPdf>());

        string normalizado = itemsResumen.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        bool tieneSaltos = normalizado.Contains('\n');
        bool tienePuntoYComa = normalizado.Contains(';');

        if (tieneSaltos || tienePuntoYComa)
        {
            char[] separadores = tieneSaltos ? new[] { '\n', ';' } : new[] { ';' };
            var partes = normalizado
                .Split(separadores, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            if (partes.Count >= 1)
            {
                var resultado = new List<ItemProductoPdf>(partes.Count);
                foreach (var parte in partes)
                {
                    string limpia = parte.TrimStart('•', '-', '*').Trim();
                    if (string.IsNullOrWhiteSpace(limpia))
                        continue;

                    var m = RegexItemConImporte.Match(limpia);
                    if (m.Success)
                    {
                        resultado.Add(ConstruirItemProducto(
                            m.Groups["desc"].Value.Trim(),
                            m.Groups["monto"].Value.Trim()));
                    }
                    else
                    {
                        resultado.Add(new ItemProductoPdf(limpia, null));
                    }
                }

                if (resultado.Count > 0)
                    return (true, resultado);
            }
        }

        // Un solo ítem con formato inequívoco "Descripción (S/ XX.XX)"
        var matchUnico = RegexItemConImporte.Match(normalizado);
        if (matchUnico.Success)
        {
            return (true, new[]
            {
                ConstruirItemProducto(
                    matchUnico.Groups["desc"].Value.Trim(),
                    matchUnico.Groups["monto"].Value.Trim())
            });
        }

        // Texto libre sin estructura inequívoca: conservar intacto sin inventar campos.
        return (false, new[] { new ItemProductoPdf(normalizado, null) });
    }

    /// <summary>
    /// Detecta inconsistencias objetivas en los productos persistidos sin modificar importes
    /// ni asumir que la suma de ítems deba igualar al subtotal del comprobante.
    /// </summary>
    internal static bool DetectarInconsistenciasProductos(
        IReadOnlyList<ItemProductoPdf> items,
        decimal montoTotalGasto)
    {
        if (items is null || items.Count == 0)
            return false;

        foreach (var item in items)
        {
            if (item.EsImporteCeroAmbiguo || (item.MontoNumerico.HasValue && item.MontoNumerico.Value < 0m))
                return true;

            if (RegexLineaResumenComoProducto.IsMatch(item.Descripcion))
                return true;

            if (items.Count >= 2 && montoTotalGasto > 0m &&
                item.MontoNumerico.HasValue && item.MontoNumerico.Value >= montoTotalGasto)
            {
                return true;
            }

            if (RegexRuidoOcrProducto.IsMatch(item.Descripcion))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Evita repetir innecesariamente proveedor y número de comprobante cuando la descripción
    /// reproduce textualmente el patrón "{Proveedor} ({SerieNumero})", sin ocultar información necesaria.
    /// </summary>
    internal static (string ConceptoVisible, string? ProveedorAdicional) FormatearConceptoYProveedor(
        string descripcion,
        string proveedor,
        string serieNumero)
    {
        string descLimpia = string.IsNullOrWhiteSpace(descripcion) ? "Sin descripción" : descripcion.Trim();
        string provLimpio = proveedor?.Trim() ?? string.Empty;
        string serieLimpia = serieNumero?.Trim() ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(serieLimpia))
        {
            string sufijoSerie = $"({serieLimpia})";
            if (descLimpia.EndsWith(sufijoSerie, StringComparison.OrdinalIgnoreCase))
            {
                string sinSerie = descLimpia[..^sufijoSerie.Length].Trim();
                if (!string.IsNullOrWhiteSpace(sinSerie))
                {
                    descLimpia = sinSerie;
                }
            }
        }

        bool omitirProveedor = string.IsNullOrWhiteSpace(provLimpio) ||
                               string.Equals(provLimpio, descLimpia, StringComparison.OrdinalIgnoreCase) ||
                               descLimpia.Contains(provLimpio, StringComparison.OrdinalIgnoreCase);

        return (descLimpia, omitirProveedor ? null : provLimpio);
    }
    private static readonly PdfColor Blanco = new(0xFF, 0xFF, 0xFF);
    private static readonly PdfColor AmbarFondo = new(0xFE, 0xF3, 0xC7);
    private static readonly PdfColor AmbarBorde = new(0xD9, 0x77, 0x06);
    private static readonly PdfColor AmbarTexto = new(0x92, 0x40, 0x0E);
    private static readonly PdfColor VerdeFondo = new(0xE8, 0xF8, 0xF0);
    private static readonly PdfColor VerdeTexto = new(0x1E, 0x8E, 0x53);
    private static readonly PdfColor RojoFondo = new(0xFE, 0xE2, 0xE2);
    private static readonly PdfColor RojoTexto = new(0x99, 0x1B, 0x1B);

    private readonly record struct PdfColor(byte R, byte G, byte B)
    {
        public string FillOp => $"{(R / 255.0).ToString("0.###", CultureInfo.InvariantCulture)} {(G / 255.0).ToString("0.###", CultureInfo.InvariantCulture)} {(B / 255.0).ToString("0.###", CultureInfo.InvariantCulture)} rg";
        public string StrokeOp => $"{(R / 255.0).ToString("0.###", CultureInfo.InvariantCulture)} {(G / 255.0).ToString("0.###", CultureInfo.InvariantCulture)} {(B / 255.0).ToString("0.###", CultureInfo.InvariantCulture)} RG";
    }

    private sealed class PaginaPdf
    {
        public StringBuilder Stream { get; } = new(4096);
    }

    private readonly List<PaginaPdf> _paginas = new();
    private PaginaPdf _paginaActual = null!;
    private double _cursorY;
    private DocumentoRendicionPdfDatos _datos = null!;

    public int Generar(DocumentoRendicionPdfDatos datos, Stream salida, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(datos);
        ArgumentNullException.ThrowIfNull(salida);

        _datos = datos;
        _paginas.Clear();

        cancellationToken.ThrowIfCancellationRequested();

        IniciarNuevaPagina(esPortada: true);
        DibujarEncabezadoPrincipal();

        if (!string.IsNullOrWhiteSpace(datos.NotaDocumental))
        {
            bool esAvisoAlerta = !string.Equals(datos.EstadoCrudo, "Enviada", StringComparison.OrdinalIgnoreCase);
            DibujarBannerDocumental(datos.NotaDocumental, esAvisoAlerta);
        }

        DibujarBloqueTrabajador();

        if (datos.EsMultimonedaHistorico)
        {
            DibujarBannerAdvertencia(
                "Registro histórico con monedas mixtas (PEN y USD): los subtotales y totales se muestran por separado sin combinar monedas.");
        }

        DibujarTablaDetalleGastos(cancellationToken);
        DibujarCierreAdministrativo();

        cancellationToken.ThrowIfCancellationRequested();

        // Segunda pasada: numeración consistente "Página X de Y" en todas las páginas.
        int totalPaginas = _paginas.Count;
        for (int i = 0; i < totalPaginas; i++)
        {
            DibujarPiePagina(_paginas[i], i + 1, totalPaginas);
        }

        EscribirDocumentoPdf14(salida, cancellationToken);
        return totalPaginas;
    }

    private void IniciarNuevaPagina(bool esPortada)
    {
        _paginaActual = new PaginaPdf();
        _paginas.Add(_paginaActual);

        // Fondo blanco explícito en toda la hoja A4.
        RectanguloRelleno(_paginaActual, 0, 0, PageWidth, PageHeight, Blanco);

        if (!esPortada)
        {
            // Encabezado compacto recurrente en páginas 2..N.
            RectanguloRelleno(_paginaActual, 0, 0, PageWidth, 4, AzulPrincipal);
            RectanguloRelleno(_paginaActual, 0, 4, PageWidth, 1.5, AzulSecundario);

            Texto(_paginaActual, "INTAI S.A.C.", MarginX, 20, 9.2, negrita: true, AzulPrincipal);
            Texto(_paginaActual, $"{_datos.EncabezadoRecurrente} · {_datos.CodigoRendicion}", MarginX + 74, 20, 8.2, negrita: false, TextoGris);
            TextoAlineadoDerecha(_paginaActual, $"Estado: {_datos.EstadoRealEtiqueta}", PageWidth - MarginX, 20, 8.2, negrita: true, AzulSecundario);

            Linea(_paginaActual, MarginX, 25, PageWidth - MarginX, 25, BordeSuave, 0.7);
            _cursorY = 33;
        }
        else
        {
            _cursorY = MarginTop;
        }
    }

    private void AsegurarEspacio(double alturaRequerida, Action? accionAlAbrirNuevaPagina = null)
    {
        if (_cursorY + alturaRequerida <= MaxBodyY)
            return;

        IniciarNuevaPagina(esPortada: false);
        accionAlAbrirNuevaPagina?.Invoke();
    }

    private void DibujarEncabezadoPrincipal()
    {
        // Franja superior corporativa
        RectanguloRelleno(_paginaActual, 0, 0, PageWidth, 5, AzulPrincipal);
        RectanguloRelleno(_paginaActual, 0, 5, PageWidth, 1.8, AzulSecundario);

        double top = 14;
        bool tieneSubtitulo = !string.IsNullOrWhiteSpace(_datos.SubtituloIdentificacion);
        double altoBanner = tieneSubtitulo ? 68 : 58;
        RectanguloConBorde(_paginaActual, MarginX, top, ContentWidth, altoBanner, FondoClaro, BordeSuave, 0.8);
        RectanguloRelleno(_paginaActual, MarginX, top, 5, altoBanner, AzulPrincipal);

        // Columna izquierda: identidad tipográfica INTAI S.A.C.
        Texto(_paginaActual, "INTAI S.A.C.", MarginX + 14, top + 19, 15.5, negrita: true, AzulPrincipal);
        Texto(_paginaActual, _datos.TituloDocumento, MarginX + 14, top + 33, 9.8, negrita: true, AzulSecundario);
        if (tieneSubtitulo)
        {
            Texto(_paginaActual, _datos.SubtituloIdentificacion!, MarginX + 14, top + 45, 8.1, negrita: true, AmbarTexto);
            Texto(_paginaActual, $"Código de rendición: {_datos.CodigoRendicion}", MarginX + 14, top + 58, 8.2, negrita: false, TextoOscuro);
        }
        else
        {
            Texto(_paginaActual, $"Código de rendición: {_datos.CodigoRendicion}", MarginX + 14, top + 48, 8.2, negrita: false, TextoOscuro);
        }

        // Columna derecha: estado real y fechas
        var (fondoEst, textoEst) = ColoresEstado(_datos.EstadoCrudo, _datos.TipoDocumento);
        string etiquetaEstado = _datos.EstadoRealEtiqueta;
        double anchoBadge = Math.Max(100, MedirAnchoTexto(etiquetaEstado, 8.1, negrita: true) + 18);
        double badgeX = PageWidth - MarginX - 12 - anchoBadge;
        double badgeY = top + 8;
        RectanguloConBorde(_paginaActual, badgeX, badgeY, anchoBadge, 18, fondoEst, textoEst, 0.75);
        TextoCentrado(_paginaActual, etiquetaEstado, badgeX, badgeX + anchoBadge, badgeY + 12.2, 8.1, negrita: true, textoEst);

        TextoAlineadoDerecha(
            _paginaActual,
            $"Fecha creación: {_datos.FechaCreacion:dd/MM/yyyy HH:mm}",
            PageWidth - MarginX - 12,
            top + (tieneSubtitulo ? 42 : 39),
            7.8,
            negrita: false,
            TextoGris);

        TextoAlineadoDerecha(
            _paginaActual,
            $"Fecha generación: {_datos.FechaGeneracion:dd/MM/yyyy HH:mm}",
            PageWidth - MarginX - 12,
            top + (tieneSubtitulo ? 54 : 50),
            7.8,
            negrita: false,
            TextoGris);

        _cursorY = top + altoBanner + 7;
    }

    private void DibujarBannerDocumental(string mensaje, bool esAvisoAlerta)
    {
        var lineas = EnvolverTexto(mensaje, ContentWidth - 26, 7.8, negrita: false);
        double alto = lineas.Count * 9.8 + 7;
        AsegurarEspacio(alto + 5);

        PdfColor fondo = esAvisoAlerta ? AmbarFondo : FondoCeleste;
        PdfColor borde = esAvisoAlerta ? AmbarBorde : AzulSecundario;
        PdfColor texto = esAvisoAlerta ? AmbarTexto : AzulPrincipal;

        RectanguloConBorde(_paginaActual, MarginX, _cursorY, ContentWidth, alto, fondo, borde, 0.7);
        RectanguloRelleno(_paginaActual, MarginX, _cursorY, 3.5, alto, borde);
        for (int i = 0; i < lineas.Count; i++)
        {
            Texto(_paginaActual, lineas[i], MarginX + 10, _cursorY + 10.5 + i * 9.8, 7.8, negrita: i == 0, texto);
        }

        _cursorY += alto + 6;
    }

    private void DibujarBloqueTrabajador()
    {
        double headerH = 17;
        var camposIzq = new List<(string Etiqueta, string Valor)>
        {
            ("Trabajador:", string.IsNullOrWhiteSpace(_datos.NombreTrabajador) ? "No registrado" : _datos.NombreTrabajador)
        };
        if (!string.IsNullOrWhiteSpace(_datos.CorreoTrabajador))
        {
            camposIzq.Add(("Correo electrónico:", _datos.CorreoTrabajador));
        }
        camposIzq.Add(("Motivo / Título:", string.IsNullOrWhiteSpace(_datos.TituloRendicion) ? "Sin título" : _datos.TituloRendicion));
        if (!string.IsNullOrWhiteSpace(_datos.DescripcionRendicion))
        {
            camposIzq.Add(("Descripción:", _datos.DescripcionRendicion));
        }

        var camposDer = new List<(string Etiqueta, string Valor)>
        {
            ("Periodo de gastos:", _datos.PeriodoGastos),
            ("Moneda:", _datos.EtiquetaMonedaGeneral),
            ("Cantidad de gastos:", $"{_datos.CantidadGastos} gasto{(_datos.CantidadGastos == 1 ? string.Empty : "s")}")
        };
        if (_datos.FechaEnvio.HasValue)
        {
            camposDer.Add(("Preparada para envío:", _datos.FechaEnvio.Value.ToString("dd/MM/yyyy HH:mm")));
        }

        double colGap = 14;
        double colW = (ContentWidth - 22 - colGap) / 2.0;

        double altIzq = CalcularAlturaListaCampos(camposIzq, colW);
        double altDer = CalcularAlturaListaCampos(camposDer, colW);
        double cuerpoH = Math.Max(altIzq, altDer) + 9;
        double totalH = headerH + cuerpoH;

        AsegurarEspacio(totalH + 8);

        // Encabezado tarjeta
        RectanguloRelleno(_paginaActual, MarginX, _cursorY, ContentWidth, headerH, AzulPrincipal);
        Texto(_paginaActual, "DATOS DEL TRABAJADOR Y DE LA RENDICIÓN", MarginX + 10, _cursorY + 11.8, 8.2, negrita: true, Blanco);

        // Cuerpo tarjeta
        RectanguloConBorde(_paginaActual, MarginX, _cursorY + headerH, ContentWidth, cuerpoH, Blanco, BordeSuave, 0.7);

        double startY = _cursorY + headerH + 6;
        DibujarListaCampos(camposIzq, MarginX + 11, startY, colW);
        DibujarListaCampos(camposDer, MarginX + 11 + colW + colGap, startY, colW);

        _cursorY += totalH + 8;
    }

    private double CalcularAlturaListaCampos(IReadOnlyList<(string Etiqueta, string Valor)> campos, double anchoCol)
    {
        double h = 0;
        foreach (var (etq, val) in campos)
        {
            double etqW = MedirAnchoTexto(etq, 7.8, negrita: true) + 5;
            double valW = Math.Max(60, anchoCol - etqW);
            var lineas = EnvolverTexto(val, valW, 8.0, negrita: false);
            h += Math.Max(1, lineas.Count) * 10.2 + 2.2;
        }
        return h;
    }

    private void DibujarListaCampos(IReadOnlyList<(string Etiqueta, string Valor)> campos, double x, double y, double anchoCol)
    {
        double curY = y;
        foreach (var (etq, val) in campos)
        {
            double etqW = MedirAnchoTexto(etq, 7.8, negrita: true) + 5;
            double valW = Math.Max(60, anchoCol - etqW);
            var lineas = EnvolverTexto(val, valW, 8.0, negrita: false);

            Texto(_paginaActual, etq, x, curY + 7.5, 7.8, negrita: true, TextoGris);
            for (int i = 0; i < lineas.Count; i++)
            {
                Texto(_paginaActual, lineas[i], x + etqW, curY + 7.5 + i * 10.2, 8.0, negrita: false, TextoOscuro);
            }
            curY += Math.Max(1, lineas.Count) * 10.2 + 2.2;
        }
    }

    private void DibujarBannerAdvertencia(string mensaje)
    {
        var lineas = EnvolverTexto(mensaje, ContentWidth - 36, 7.8, negrita: true);
        double alto = lineas.Count * 10.0 + 8;
        AsegurarEspacio(alto + 6);

        RectanguloConBorde(_paginaActual, MarginX, _cursorY, ContentWidth, alto, AmbarFondo, AmbarBorde, 0.8);
        for (int i = 0; i < lineas.Count; i++)
        {
            Texto(_paginaActual, lineas[i], MarginX + 10, _cursorY + 11 + i * 10.0, 7.8, negrita: i == 0, AmbarTexto);
        }

        _cursorY += alto + 6;
    }

    private void DibujarTituloSeccion(string titulo)
    {
        RectanguloRelleno(_paginaActual, MarginX, _cursorY + 1, 3.5, 11.5, AzulSecundario);
        Texto(_paginaActual, titulo, MarginX + 9, _cursorY + 10.2, 9.6, negrita: true, AzulPrincipal);
        _cursorY += 15;
    }

    private void DibujarTablaDetalleGastos(CancellationToken ct)
    {
        // Anchos de columna redistribuidos sin columna Anexo (suma exacta = 523.28 pt)
        double[] cols = [22.0, 56.0, 155.28, 102.0, 62.0, 60.0, 66.0];
        string[] headers = ["#", "Fecha gasto", "Concepto / Categoría / Proveedor", "Comprobante", "Subtotal", "IGV", "Total"];

        AsegurarEspacio(56);
        DibujarTituloSeccion("DETALLE DE GASTOS");
        DibujarEncabezadoTabla(cols, headers);

        if (_datos.FilasGastos.Count == 0)
        {
            double altoVacio = 30;
            RectanguloConBorde(_paginaActual, MarginX, _cursorY, ContentWidth, altoVacio, FondoClaro, BordeSuave, 0.7);
            TextoCentrado(_paginaActual, "Esta rendición no tiene gastos asociados.", MarginX, MarginX + ContentWidth, _cursorY + 18, 8.6, negrita: false, TextoGris);
            _cursorY += altoVacio + 12;
            return;
        }

        for (int idx = 0; idx < _datos.FilasGastos.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            var fila = _datos.FilasGastos[idx];

            // Construir líneas legibles por columna evitando repetición innecesaria de proveedor/número
            var (conceptoVisible, proveedorAdicional) = FormatearConceptoYProveedor(
                fila.Descripcion,
                fila.Proveedor,
                fila.SerieNumero);

            var colConcepto = new List<(string Texto, bool Negrita, PdfColor Color)>();
            foreach (var l in EnvolverTexto(conceptoVisible, cols[2] - 8, 8.2, negrita: true))
                colConcepto.Add((l, true, TextoOscuro));

            string categoriaTexto = string.IsNullOrWhiteSpace(fila.Categoria) ? "No registrado" : fila.Categoria.Trim();
            foreach (var l in EnvolverTexto($"Cat.: {categoriaTexto}", cols[2] - 8, 7.6, negrita: false))
                colConcepto.Add((l, false, TextoGris));

            if (!string.IsNullOrWhiteSpace(proveedorAdicional))
            {
                foreach (var l in EnvolverTexto($"Prov.: {proveedorAdicional}", cols[2] - 8, 7.6, negrita: false))
                    colConcepto.Add((l, false, TextoGris));
            }
            else if (string.IsNullOrWhiteSpace(fila.Proveedor))
            {
                foreach (var l in EnvolverTexto("Prov.: No registrado", cols[2] - 8, 7.5, negrita: false))
                    colConcepto.Add((l, false, TextoGris));
            }

            var colComp = new List<(string Texto, bool Negrita, PdfColor Color)>();
            string tipo = string.IsNullOrWhiteSpace(fila.TipoComprobante) ? "No registrado" : fila.TipoComprobante;
            foreach (var l in EnvolverTexto(tipo, cols[3] - 8, 7.9, negrita: true))
                colComp.Add((l, true, TextoOscuro));

            string serieTexto = !string.IsNullOrWhiteSpace(fila.SerieNumero)
                ? fila.SerieNumero
                : "Serie/N°: No registrado";
            foreach (var l in EnvolverTexto(serieTexto, cols[3] - 8, 7.6, negrita: false))
                colComp.Add((l, false, TextoGris));

            if (!string.IsNullOrWhiteSpace(fila.RucEmisor))
            {
                foreach (var l in EnvolverTexto($"RUC: {fila.RucEmisor}", cols[3] - 8, 7.5, negrita: false))
                    colComp.Add((l, false, TextoGris));
            }

            string emisionTexto = fila.FechaComprobante.HasValue
                ? $"Emisión: {fila.FechaComprobante.Value:dd/MM/yyyy}"
                : "Emisión: No registrada";
            foreach (var l in EnvolverTexto(emisionTexto, cols[3] - 8, 7.5, negrita: false))
                colComp.Add((l, false, TextoGris));

            var colSub = EnvolverTexto(fila.TextoSubtotal, cols[4] - 8, 7.9, negrita: false);
            var colIgv = EnvolverTexto(fila.TextoIgv, cols[5] - 8, 7.9, negrita: false);
            var colTot = EnvolverTexto(fila.TextoTotal, cols[6] - 8, 8.4, negrita: true);

            int maxLineas = Math.Max(
                Math.Max(colConcepto.Count, colComp.Count),
                Math.Max(Math.Max(colSub.Count, colIgv.Count), colTot.Count));
            double altoPrincipal = Math.Max(24, maxLineas * 10.2 + 8);

            // Detalle opcional de productos: solo si el usuario activó la opción y existen datos persistidos.
            bool esListaEstructurada = false;
            IReadOnlyList<ItemProductoPdf> itemsRegistrados = Array.Empty<ItemProductoPdf>();
            bool tieneAdvertenciaOcr = false;
            if (_datos.IncluirDetalleProductos && !string.IsNullOrWhiteSpace(fila.ItemsResumen))
            {
                (esListaEstructurada, itemsRegistrados) = ParsearItemsRegistrados(fila.ItemsResumen);
                tieneAdvertenciaOcr = DetectarInconsistenciasProductos(itemsRegistrados, fila.MontoTotalGasto);
            }

            double anchoBloqueItems = ContentWidth - cols[0];
            double xItemsIzq = MarginX + cols[0];
            double anchoMontoItem = 112.0;
            double anchoDescConMonto = anchoBloqueItems - 20 - anchoMontoItem - 8;
            double anchoDescLibre = anchoBloqueItems - 20;

            var filasItemsRender = new List<(List<string> LineasDesc, string? ImporteTexto, bool EsCeroAmbiguo)>();
            double altoItems = 0;
            if (itemsRegistrados.Count > 0)
            {
                altoItems = 13.5; // Encabezado compacto del bloque de detalle de productos
                foreach (var item in itemsRegistrados)
                {
                    string? importeMostrar = !string.IsNullOrEmpty(item.Importe)
                        ? (item.EsImporteCeroAmbiguo ? $"{item.Importe} (no confirmado)" : item.Importe)
                        : null;
                    double anchoTexto = !string.IsNullOrEmpty(importeMostrar) ? anchoDescConMonto : anchoDescLibre;
                    string prefijo = esListaEstructurada ? "• " : string.Empty;
                    var env = EnvolverTexto(prefijo + item.Descripcion, anchoTexto, 7.6, negrita: false);
                    filasItemsRender.Add((env, importeMostrar, item.EsImporteCeroAmbiguo));
                    altoItems += env.Count * 9.5 + 2.2;
                }
                if (tieneAdvertenciaOcr)
                {
                    var envWarn = EnvolverTexto(TextoAdvertenciaProductosOcr, anchoBloqueItems - 24, 7.3, negrita: false);
                    altoItems += envWarn.Count * 9.2 + 5;
                }
                altoItems += 3;
            }

            bool cabeCompletoEnPagina = (_cursorY + altoPrincipal + altoItems <= MaxBodyY) || (altoPrincipal + altoItems <= (MaxBodyY - 62));
            if (cabeCompletoEnPagina)
            {
                AsegurarEspacio(altoPrincipal + altoItems + 4, () => DibujarEncabezadoTabla(cols, headers));
            }
            else
            {
                AsegurarEspacio(altoPrincipal + 4, () => DibujarEncabezadoTabla(cols, headers));
            }

            PdfColor fondoFila = idx % 2 == 0 ? Blanco : FondoClaro;
            RectanguloConBorde(_paginaActual, MarginX, _cursorY, ContentWidth, altoPrincipal, fondoFila, BordeSuave, 0.55);

            // Líneas verticales suaves en el bloque principal
            double vx = MarginX;
            for (int c = 0; c < cols.Length - 1; c++)
            {
                vx += cols[c];
                Linea(_paginaActual, vx, _cursorY, vx, _cursorY + altoPrincipal, BordeSuave, 0.4);
            }

            double yText = _cursorY + 12.0;
            double cx = MarginX;

            // Col 0: #
            TextoCentrado(_paginaActual, fila.Correlativo.ToString(CultureInfo.InvariantCulture), cx, cx + cols[0], yText, 8.2, negrita: true, AzulPrincipal);
            cx += cols[0];

            // Col 1: Fecha del gasto
            TextoCentrado(_paginaActual, fila.Fecha.ToString("dd/MM/yyyy"), cx, cx + cols[1], yText, 8.0, negrita: false, TextoOscuro);
            cx += cols[1];

            // Col 2: Concepto / Categoría / Proveedor
            for (int i = 0; i < colConcepto.Count; i++)
            {
                var (t, neg, color) = colConcepto[i];
                Texto(_paginaActual, t, cx + 4.5, yText + i * 10.2, neg ? 8.2 : 7.6, neg, color);
            }
            cx += cols[2];

            // Col 3: Comprobante (Tipo, Serie/Número, RUC si aplica, Fecha de emisión)
            for (int i = 0; i < colComp.Count; i++)
            {
                var (t, neg, color) = colComp[i];
                Texto(_paginaActual, t, cx + 4.5, yText + i * 10.2, neg ? 7.9 : 7.5, neg, color);
            }
            cx += cols[3];

            // Col 4: Subtotal
            bool subEsNoDisp = fila.TextoSubtotal.StartsWith("No ", StringComparison.OrdinalIgnoreCase);
            PdfColor colorSub = fila.DesgloseRequiereRevision ? AmbarTexto : (subEsNoDisp ? TextoGris : TextoOscuro);
            for (int i = 0; i < colSub.Count; i++)
            {
                TextoAlineadoDerecha(_paginaActual, colSub[i], cx + cols[4] - 4.5, yText + i * 10.2, 7.9, negrita: false, colorSub);
            }
            cx += cols[4];

            // Col 5: IGV
            bool igvEsNoDisp = fila.TextoIgv.StartsWith("No ", StringComparison.OrdinalIgnoreCase);
            PdfColor colorIgv = fila.DesgloseRequiereRevision ? AmbarTexto : (igvEsNoDisp ? TextoGris : TextoOscuro);
            for (int i = 0; i < colIgv.Count; i++)
            {
                TextoAlineadoDerecha(_paginaActual, colIgv[i], cx + cols[5] - 4.5, yText + i * 10.2, 7.9, negrita: false, colorIgv);
            }
            cx += cols[5];

            // Col 6: Total
            for (int i = 0; i < colTot.Count; i++)
            {
                TextoAlineadoDerecha(_paginaActual, colTot[i], cx + cols[6] - 4.5, yText + i * 10.2, 8.4, negrita: true, AzulPrincipal);
            }

            _cursorY += altoPrincipal;

            // Bloque estructurado y legible de productos registrados (solo si fue activado)
            if (filasItemsRender.Count > 0)
            {
                DibujarBloqueProductosGasto(
                    fila.Correlativo,
                    esListaEstructurada,
                    tieneAdvertenciaOcr,
                    filasItemsRender,
                    xItemsIzq,
                    anchoBloqueItems,
                    cols,
                    headers);
            }
        }

        _cursorY += 9;
    }

    private void DibujarBloqueProductosGasto(
        int correlativoGasto,
        bool esListaEstructurada,
        bool tieneAdvertenciaOcr,
        IReadOnlyList<(List<string> LineasDesc, string? ImporteTexto, bool EsCeroAmbiguo)> items,
        double xItemsIzq,
        double anchoBloque,
        double[] cols,
        string[] headers)
    {
        string tituloBloque = esListaEstructurada
            ? $"Detalle de productos registrados ({items.Count})"
            : "Detalle registrado del comprobante";

        var lineasAdvertencia = tieneAdvertenciaOcr
            ? EnvolverTexto(TextoAdvertenciaProductosOcr, anchoBloque - 24, 7.3, negrita: false)
            : new List<string>();
        double altoAdvertencia = tieneAdvertenciaOcr ? lineasAdvertencia.Count * 9.2 + 5 : 0;

        int idxItem = 0;
        bool primeraParte = true;
        while (idxItem < items.Count)
        {
            double encabezadoH = 13.5;
            double altoDisponible = MaxBodyY - _cursorY - 5;
            double altoPrimerItem = items[idxItem].LineasDesc.Count * 9.5 + 2.2;

            if (altoDisponible < encabezadoH + altoPrimerItem + 5)
            {
                IniciarNuevaPagina(esPortada: false);
                DibujarEncabezadoTabla(cols, headers);
                altoDisponible = MaxBodyY - _cursorY - 5;
            }

            // Determinar cuántos ítems caben limpiamente en esta página
            double altoAcumulado = encabezadoH + 3;
            int inicioBloque = idxItem;
            while (idxItem < items.Count)
            {
                double hItem = items[idxItem].LineasDesc.Count * 9.5 + 2.2;
                double extraFinal = (idxItem == items.Count - 1) ? altoAdvertencia : 0;
                if (idxItem > inicioBloque && altoAcumulado + hItem + extraFinal > altoDisponible)
                    break;
                altoAcumulado += hItem;
                idxItem++;
            }

            bool incluirAdvertenciaAqui = tieneAdvertenciaOcr && idxItem >= items.Count;
            if (incluirAdvertenciaAqui)
            {
                altoAcumulado += altoAdvertencia;
            }

            // Contenedor visual limpio alineado con el cuerpo de la tabla
            RectanguloConBorde(_paginaActual, MarginX, _cursorY, ContentWidth, altoAcumulado, FondoItems, BordeSuave, 0.5);
            RectanguloRelleno(_paginaActual, MarginX, _cursorY, 3, altoAcumulado, AzulSecundario);

            string etiquetaEnc = primeraParte
                ? tituloBloque
                : $"Detalle de productos registrados — Gasto #{correlativoGasto} (continuación)";
            Texto(_paginaActual, etiquetaEnc, xItemsIzq + 8, _cursorY + 10.0, 7.4, negrita: true, AzulPrincipal);

            double yFila = _cursorY + encabezadoH + 1.5;
            for (int k = inicioBloque; k < idxItem; k++)
            {
                var (lineasDesc, importeTexto, esCeroAmbiguo) = items[k];
                if (k > inicioBloque)
                {
                    Linea(_paginaActual, xItemsIzq + 8, yFila - 1.8, PageWidth - MarginX - 8, yFila - 1.8, BordeSuave, 0.3);
                }

                for (int l = 0; l < lineasDesc.Count; l++)
                {
                    Texto(_paginaActual, lineasDesc[l], xItemsIzq + 8, yFila + 7.2 + l * 9.5, 7.6, negrita: false, TextoOscuro);
                }

                if (!string.IsNullOrEmpty(importeTexto))
                {
                    PdfColor colorImp = esCeroAmbiguo ? AmbarTexto : AzulPrincipal;
                    TextoAlineadoDerecha(_paginaActual, importeTexto, PageWidth - MarginX - 10, yFila + 7.2, esCeroAmbiguo ? 7.3 : 7.6, negrita: !esCeroAmbiguo, colorImp);
                }

                yFila += lineasDesc.Count * 9.5 + 2.2;
            }

            if (incluirAdvertenciaAqui)
            {
                double warnH = lineasAdvertencia.Count * 9.2 + 4;
                RectanguloConBorde(_paginaActual, xItemsIzq + 6, yFila, anchoBloque - 14, warnH, AmbarFondo, AmbarBorde, 0.45);
                for (int w = 0; w < lineasAdvertencia.Count; w++)
                {
                    Texto(_paginaActual, lineasAdvertencia[w], xItemsIzq + 11, yFila + 8.4 + w * 9.2, 7.2, negrita: false, AmbarTexto);
                }
            }

            _cursorY += altoAcumulado;
            primeraParte = false;
        }
    }

    private void DibujarEncabezadoTabla(double[] cols, string[] headers)
    {
        double h = 19;
        RectanguloRelleno(_paginaActual, MarginX, _cursorY, ContentWidth, h, AzulPrincipal);

        double cx = MarginX;
        for (int i = 0; i < cols.Length; i++)
        {
            if (i == 0 || i == 1)
                TextoCentrado(_paginaActual, headers[i], cx, cx + cols[i], _cursorY + 12.5, 7.9, negrita: true, Blanco);
            else if (i is 4 or 5 or 6)
                TextoAlineadoDerecha(_paginaActual, headers[i], cx + cols[i] - 4.5, _cursorY + 12.5, 7.9, negrita: true, Blanco);
            else
                Texto(_paginaActual, headers[i], cx + 4.5, _cursorY + 12.5, 7.9, negrita: true, Blanco);

            cx += cols[i];
        }

        _cursorY += h;
    }

    private sealed record LayoutResumenMoneda(
        ResumenMonedaPdf Resumen,
        string TextoTotal,
        double AnchoCajaTotal,
        List<string> LineasSubtotal,
        List<string> LineasIgv,
        List<string> LineasNota,
        double AltoFilaSuperior,
        double AltoTotalSeccion);

    private List<LayoutResumenMoneda> ConstruirLayoutResumenFinanciero()
    {
        var resultado = new List<LayoutResumenMoneda>(_datos.ResumenesPorMoneda.Count);
        const double xValorRelativo = 104.0;
        const double paddingHorizontal = 11.0;

        foreach (var res in _datos.ResumenesPorMoneda)
        {
            string textoTotal = $"{res.SimboloMoneda} {res.TotalReal:N2}";
            double anchoMinLabel = MedirAnchoTexto("TOTAL DE LA RENDICIÓN", 7.1, negrita: true) + 22;
            double anchoMonto = MedirAnchoTexto(textoTotal, 12.2, negrita: true) + 24;
            double anchoCajaTotal = Math.Max(148.0, Math.Max(anchoMinLabel, anchoMonto));

            double anchoDisponibleIzq = ContentWidth - paddingHorizontal * 2 - anchoCajaTotal - 14.0;
            double anchoValorTrib = Math.Max(90.0, anchoDisponibleIzq - xValorRelativo);

            var lineasSub = EnvolverTexto(res.TextoSubtotalResumen, anchoValorTrib, 8.0, negrita: false);
            var lineasIgv = EnvolverTexto(res.TextoIgvResumen, anchoValorTrib, 8.0, negrita: false);
            var lineasNota = !string.IsNullOrWhiteSpace(res.NotaTributaria)
                ? EnvolverTexto(res.NotaTributaria, ContentWidth - 26, 7.5, negrita: false)
                : new List<string>();

            // Altura de columna izquierda: línea moneda/cantidad (15) + subtotal + igv
            double altIzq = 16.0 + lineasSub.Count * 10.2 + 3.0 + lineasIgv.Count * 10.2 + 4.0;
            double altSuperior = Math.Max(42.0, altIzq);
            double altTotal = altSuperior + (lineasNota.Count > 0 ? lineasNota.Count * 9.6 + 6.0 : 0.0);

            resultado.Add(new LayoutResumenMoneda(
                res,
                textoTotal,
                anchoCajaTotal,
                lineasSub,
                lineasIgv,
                lineasNota,
                altSuperior,
                altTotal));
        }

        return resultado;
    }

    private double CalcularAlturaResumenFinanciero(IReadOnlyList<LayoutResumenMoneda> layouts)
    {
        double headerH = 18;
        double bloqueH = 0;
        for (int i = 0; i < layouts.Count; i++)
        {
            if (i > 0)
                bloqueH += 8;
            bloqueH += layouts[i].AltoTotalSeccion;
        }
        if (bloqueH < 44) bloqueH = 44;
        return headerH + bloqueH + 12;
    }

    private static double CalcularAlturaNotaComprobantesDigitales()
    {
        var lineas = EnvolverTexto(TextoReferenciaComprobantesDigitales, ContentWidth - 24, 7.9, negrita: false);
        return 13.0 + lineas.Count * 10.2 + 7.0;
    }

    private static double CalcularAlturaBloqueFirmas()
    {
        // Título de sección (15) + caja (62) + margen inferior (4)
        return 15 + 62 + 4;
    }

    /// <summary>
    /// Planifica conjuntamente el resumen financiero, la nota de comprobantes digitales
    /// y las firmas para evitar páginas prácticamente vacías dedicadas solo a firmas.
    /// </summary>
    private void DibujarCierreAdministrativo()
    {
        var layoutsResumen = ConstruirLayoutResumenFinanciero();
        double altoResumen = CalcularAlturaResumenFinanciero(layoutsResumen);
        double altoNota = CalcularAlturaNotaComprobantesDigitales();
        double altoFirmas = CalcularAlturaBloqueFirmas();
        const double espacioEntreBloques = 8.0;
        double altoConjunto = altoResumen + espacioEntreBloques + altoNota + espacioEntreBloques + altoFirmas;
        double espacioDisponiblePaginaActual = MaxBodyY - _cursorY;
        double espacioPaginaNueva = MaxBodyY - 33.0;

        if (altoConjunto <= espacioDisponiblePaginaActual)
        {
            DibujarResumenFinanciero(layoutsResumen, altoResumen, yaVerificadoEspacio: true);
            _cursorY += espacioEntreBloques;
            DibujarNotaComprobantesDigitales(yaVerificadoEspacio: true);
            _cursorY += espacioEntreBloques;
            DibujarBloqueFirmas(yaVerificadoEspacio: true);
        }
        else if (altoConjunto <= espacioPaginaNueva)
        {
            IniciarNuevaPagina(esPortada: false);
            DibujarResumenFinanciero(layoutsResumen, altoResumen, yaVerificadoEspacio: true);
            _cursorY += espacioEntreBloques;
            DibujarNotaComprobantesDigitales(yaVerificadoEspacio: true);
            _cursorY += espacioEntreBloques;
            DibujarBloqueFirmas(yaVerificadoEspacio: true);
        }
        else
        {
            DibujarResumenFinanciero(layoutsResumen, altoResumen, yaVerificadoEspacio: false);
            _cursorY += espacioEntreBloques;
            if (altoNota + espacioEntreBloques + altoFirmas <= MaxBodyY - _cursorY)
            {
                DibujarNotaComprobantesDigitales(yaVerificadoEspacio: true);
                _cursorY += espacioEntreBloques;
                DibujarBloqueFirmas(yaVerificadoEspacio: true);
            }
            else
            {
                IniciarNuevaPagina(esPortada: false);
                DibujarNotaComprobantesDigitales(yaVerificadoEspacio: true);
                _cursorY += espacioEntreBloques;
                DibujarBloqueFirmas(yaVerificadoEspacio: true);
            }
        }
    }

    private void DibujarResumenFinanciero(IReadOnlyList<LayoutResumenMoneda> layouts, double totalH, bool yaVerificadoEspacio)
    {
        double headerH = 18;
        if (!yaVerificadoEspacio)
        {
            AsegurarEspacio(totalH + 6);
        }

        RectanguloRelleno(_paginaActual, MarginX, _cursorY, ContentWidth, headerH, AzulPrincipal);
        Texto(_paginaActual, "RESUMEN FINANCIERO", MarginX + 11, _cursorY + 12.2, 8.4, negrita: true, Blanco);

        RectanguloConBorde(_paginaActual, MarginX, _cursorY + headerH, ContentWidth, totalH - headerH, Blanco, BordeSuave, 0.75);
        double curY = _cursorY + headerH + 8;

        for (int i = 0; i < layouts.Count; i++)
        {
            var lay = layouts[i];
            var res = lay.Resumen;
            if (i > 0)
            {
                Linea(_paginaActual, MarginX + 11, curY - 4, PageWidth - MarginX - 11, curY - 4, BordeSuave, 0.6);
                curY += 4;
            }

            // Bloque destacado a la derecha: Total de la rendición
            double xCaja = PageWidth - MarginX - 11 - lay.AnchoCajaTotal;
            double altoCajaTotal = 36.0;
            RectanguloConBorde(_paginaActual, xCaja, curY - 1, lay.AnchoCajaTotal, altoCajaTotal, FondoCeleste, AzulSecundario, 1.0);
            RectanguloRelleno(_paginaActual, xCaja, curY - 1, 3.5, altoCajaTotal, AzulPrincipal);
            TextoCentrado(_paginaActual, "TOTAL DE LA RENDICIÓN", xCaja + 3.5, xCaja + lay.AnchoCajaTotal, curY + 10.5, 7.0, negrita: true, AzulSecundario);
            TextoCentrado(_paginaActual, lay.TextoTotal, xCaja + 3.5, xCaja + lay.AnchoCajaTotal, curY + 26.5, 12.0, negrita: true, AzulPrincipal);

            // Columna izquierda: Moneda, cantidad de gastos, Subtotal e IGV registrados
            Texto(_paginaActual, $"Moneda: {res.EtiquetaMoneda}  ·  Cantidad de gastos: {res.CantidadGastos}", MarginX + 11, curY + 8.5, 8.5, negrita: true, AzulPrincipal);

            double xValorTrib = MarginX + 11 + 104.0;
            double yCampo = curY + 23.0;
            Texto(_paginaActual, "Subtotal registrado:", MarginX + 11, yCampo, 7.9, negrita: true, TextoGris);
            for (int l = 0; l < lay.LineasSubtotal.Count; l++)
            {
                Texto(_paginaActual, lay.LineasSubtotal[l], xValorTrib, yCampo + l * 10.2, 8.0, negrita: false, TextoOscuro);
            }

            yCampo += lay.LineasSubtotal.Count * 10.2 + 3.0;
            Texto(_paginaActual, "IGV registrado:", MarginX + 11, yCampo, 7.9, negrita: true, TextoGris);
            for (int l = 0; l < lay.LineasIgv.Count; l++)
            {
                Texto(_paginaActual, lay.LineasIgv[l], xValorTrib, yCampo + l * 10.2, 8.0, negrita: false, TextoOscuro);
            }

            curY += lay.AltoFilaSuperior;

            if (lay.LineasNota.Count > 0)
            {
                for (int j = 0; j < lay.LineasNota.Count; j++)
                {
                    Texto(_paginaActual, lay.LineasNota[j], MarginX + 11, curY + 6 + j * 9.6, 7.5, negrita: false, TextoGris, oblicua: true);
                }
                curY += lay.LineasNota.Count * 9.6 + 6.0;
            }
        }

        _cursorY += totalH;
    }

    private void DibujarNotaComprobantesDigitales(bool yaVerificadoEspacio)
    {
        var lineas = EnvolverTexto(TextoReferenciaComprobantesDigitales, ContentWidth - 24, 7.9, negrita: false);
        double alto = 13.0 + lineas.Count * 10.2 + 7.0;
        if (!yaVerificadoEspacio)
        {
            AsegurarEspacio(alto + 6);
        }

        RectanguloConBorde(_paginaActual, MarginX, _cursorY, ContentWidth, alto, FondoClaro, BordeSuave, 0.7);
        RectanguloRelleno(_paginaActual, MarginX, _cursorY, 3.5, alto, AzulSecundario);

        Texto(_paginaActual, "COMPROBANTES DIGITALES", MarginX + 11, _cursorY + 10.8, 7.6, negrita: true, AzulPrincipal);
        for (int i = 0; i < lineas.Count; i++)
        {
            Texto(_paginaActual, lineas[i], MarginX + 11, _cursorY + 21.8 + i * 10.2, 7.9, negrita: false, TextoOscuro);
        }

        _cursorY += alto;
    }

    private void DibujarBloqueFirmas(bool yaVerificadoEspacio)
    {
        double altoBloque = CalcularAlturaBloqueFirmas();
        if (!yaVerificadoEspacio)
        {
            AsegurarEspacio(altoBloque + 4);
        }

        DibujarTituloSeccion("FIRMAS Y CONFORMIDAD");

        double gap = 16;
        double boxW = (ContentWidth - gap) / 2.0;
        double boxH = 62;

        // Caja izquierda: Firma del trabajador
        double xIzq = MarginX;
        RectanguloConBorde(_paginaActual, xIzq, _cursorY, boxW, boxH, Blanco, BordeSuave, 0.7);
        Linea(_paginaActual, xIzq + 22, _cursorY + 29, xIzq + boxW - 22, _cursorY + 29, AzulPrincipal, 0.75);
        TextoCentrado(_paginaActual, "Firma del trabajador", xIzq, xIzq + boxW, _cursorY + 39.5, 8.2, negrita: true, AzulPrincipal);
        string nombreCorto = TruncarTexto(string.IsNullOrWhiteSpace(_datos.NombreTrabajador) ? "Trabajador" : _datos.NombreTrabajador, boxW - 18, 7.8, false);
        TextoCentrado(_paginaActual, nombreCorto, xIzq, xIzq + boxW, _cursorY + 49, 7.8, negrita: false, TextoOscuro);
        TextoCentrado(_paginaActual, "Fecha: ____ / ____ / ________", xIzq, xIzq + boxW, _cursorY + 57.5, 7.3, negrita: false, TextoGris);

        // Caja derecha: Conformidad administrativa (en documentos preliminares, inequívocamente pendiente)
        double xDer = MarginX + boxW + gap;
        RectanguloConBorde(_paginaActual, xDer, _cursorY, boxW, boxH, FondoClaro, BordeSuave, 0.7);
        RectanguloConBorde(_paginaActual, xDer + 14, _cursorY + 5, boxW - 28, 14, AmbarFondo, AmbarBorde, 0.55);
        TextoCentrado(_paginaActual, "Pendiente de aprobación administrativa", xDer + 14, xDer + boxW - 14, _cursorY + 14.5, 7.3, negrita: true, AmbarTexto);
        Linea(_paginaActual, xDer + 22, _cursorY + 33, xDer + boxW - 22, _cursorY + 33, BordeSuave, 0.65);
        TextoCentrado(_paginaActual, "Conformidad administrativa (manual — pendiente)", xDer, xDer + boxW, _cursorY + 43.5, 7.7, negrita: true, TextoGris);
        TextoCentrado(_paginaActual, "Espacio sin valor de aprobación registrada", xDer, xDer + boxW, _cursorY + 53.5, 7.3, negrita: false, AmbarTexto);

        _cursorY += boxH + 4;
    }

    private void DibujarPiePagina(PaginaPdf pagina, int numeroPagina, int totalPaginas)
    {
        double yLinea = PageHeight - 28;
        Linea(pagina, MarginX, yLinea, PageWidth - MarginX, yLinea, BordeSuave, 0.6);
        string textoPie = _datos.TipoDocumento == TipoDocumentoPdf.DefinitivoAprobado
            ? "INTAI S.A.C. · RendiGastos · Documento definitivo de rendición aprobada"
            : "INTAI S.A.C. · RendiGastos · Documento preliminar generado localmente sin conexión";
        Texto(pagina, textoPie, MarginX, yLinea + 12, 7.5, negrita: false, TextoGris);
        TextoAlineadoDerecha(pagina, $"Página {numeroPagina} de {totalPaginas}", PageWidth - MarginX, yLinea + 12, 7.8, negrita: true, AzulPrincipal);
    }

    private static (PdfColor Fondo, PdfColor Texto) ColoresEstado(string estadoCrudo, TipoDocumentoPdf tipoDocumento)
    {
        if (string.Equals(estadoCrudo, "Aprobada", StringComparison.OrdinalIgnoreCase))
        {
            return tipoDocumento == TipoDocumentoPdf.DefinitivoAprobado
                ? (VerdeFondo, VerdeTexto)
                : (AmbarFondo, AmbarTexto);
        }
        if (string.Equals(estadoCrudo, "Rechazada", StringComparison.OrdinalIgnoreCase))
            return (RojoFondo, RojoTexto);
        if (string.Equals(estadoCrudo, "Enviada", StringComparison.OrdinalIgnoreCase))
            return (FondoCeleste, AzulPrincipal);
        return (AmbarFondo, AmbarTexto);
    }

    // =========================================================================
    // PRIMITIVAS VECTORIALES Y DE TEXTO PDF 1.4
    // =========================================================================

    private static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static void RectanguloRelleno(PaginaPdf p, double x, double yTop, double w, double h, PdfColor color)
    {
        double pdfY = PageHeight - yTop - h;
        p.Stream.Append($"q {color.FillOp} {Fmt(x)} {Fmt(pdfY)} {Fmt(w)} {Fmt(h)} re f Q\n");
    }

    private static void RectanguloConBorde(PaginaPdf p, double x, double yTop, double w, double h, PdfColor relleno, PdfColor borde, double grosor)
    {
        double pdfY = PageHeight - yTop - h;
        p.Stream.Append($"q {relleno.FillOp} {borde.StrokeOp} {Fmt(grosor)} w {Fmt(x)} {Fmt(pdfY)} {Fmt(w)} {Fmt(h)} re B Q\n");
    }

    private static void Linea(PaginaPdf p, double x1, double y1Top, double x2, double y2Top, PdfColor color, double grosor)
    {
        double py1 = PageHeight - y1Top;
        double py2 = PageHeight - y2Top;
        p.Stream.Append($"q {color.StrokeOp} {Fmt(grosor)} w {Fmt(x1)} {Fmt(py1)} m {Fmt(x2)} {Fmt(py2)} l S Q\n");
    }

    private static void Texto(PaginaPdf p, string texto, double x, double yBaselineTop, double tamano, bool negrita, PdfColor color, bool oblicua = false)
    {
        if (string.IsNullOrEmpty(texto))
            return;

        string fuente = oblicua ? "F3" : (negrita ? "F2" : "F1");
        double pdfY = PageHeight - yBaselineTop;
        string literal = CodificarCadenaPdfWinAnsi(texto);
        p.Stream.Append($"BT /{fuente} {Fmt(tamano)} Tf {color.FillOp} 1 0 0 1 {Fmt(x)} {Fmt(pdfY)} Tm ({literal}) Tj ET\n");
    }

    private static void TextoAlineadoDerecha(PaginaPdf p, string texto, double xDerecha, double yBaselineTop, double tamano, bool negrita, PdfColor color)
    {
        double ancho = MedirAnchoTexto(texto, tamano, negrita);
        Texto(p, texto, xDerecha - ancho, yBaselineTop, tamano, negrita, color);
    }

    private static void TextoCentrado(PaginaPdf p, string texto, double xIzq, double xDer, double yBaselineTop, double tamano, bool negrita, PdfColor color)
    {
        double ancho = MedirAnchoTexto(texto, tamano, negrita);
        double x = xIzq + Math.Max(0, (xDer - xIzq - ancho) / 2.0);
        Texto(p, texto, x, yBaselineTop, tamano, negrita, color);
    }

    // =========================================================================
    // MEDICIÓN AFM HELVETICA / ENVOLTURA DE TEXTO / CODIFICACIÓN WINANSI ESPAÑOL
    // =========================================================================

    private static List<string> EnvolverTexto(string? texto, double anchoMaximo, double tamano, bool negrita)
    {
        var resultado = new List<string>();
        if (string.IsNullOrWhiteSpace(texto))
        {
            resultado.Add("-");
            return resultado;
        }

        string normalizado = texto.Replace("\r\n", "\n").Replace('\r', '\n');
        var parrafos = normalizado.Split('\n');
        foreach (var parrafo in parrafos)
        {
            var palabras = parrafo.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (palabras.Length == 0)
                continue;

            var linea = new StringBuilder();
            foreach (var palabra in palabras)
            {
                string candidato = linea.Length == 0 ? palabra : $"{linea} {palabra}";
                if (MedirAnchoTexto(candidato, tamano, negrita) <= anchoMaximo)
                {
                    linea.Clear();
                    linea.Append(candidato);
                    continue;
                }

                if (linea.Length > 0)
                {
                    resultado.Add(linea.ToString());
                    linea.Clear();
                }

                // Si una sola palabra excede el ancho de la columna, dividir por caracteres de forma limpia.
                if (MedirAnchoTexto(palabra, tamano, negrita) <= anchoMaximo)
                {
                    linea.Append(palabra);
                }
                else
                {
                    var trozo = new StringBuilder();
                    foreach (char c in palabra)
                    {
                        string prueba = trozo.ToString() + c;
                        if (trozo.Length > 0 && MedirAnchoTexto(prueba, tamano, negrita) > anchoMaximo)
                        {
                            resultado.Add(trozo.ToString());
                            trozo.Clear();
                        }
                        trozo.Append(c);
                    }
                    if (trozo.Length > 0)
                    {
                        linea.Append(trozo);
                    }
                }
            }

            if (linea.Length > 0)
            {
                resultado.Add(linea.ToString());
            }
        }

        if (resultado.Count == 0)
            resultado.Add("-");

        return resultado;
    }

    private static string TruncarTexto(string texto, double anchoMaximo, double tamano, bool negrita)
    {
        if (string.IsNullOrEmpty(texto) || MedirAnchoTexto(texto, tamano, negrita) <= anchoMaximo)
            return texto;

        const string sufijo = "...";
        double anchoSufijo = MedirAnchoTexto(sufijo, tamano, negrita);
        var sb = new StringBuilder(texto.Length);
        foreach (char c in texto)
        {
            if (MedirAnchoTexto(sb.ToString() + c, tamano, negrita) + anchoSufijo > anchoMaximo)
                break;
            sb.Append(c);
        }
        return sb.ToString().TrimEnd() + sufijo;
    }

    public static double MedirAnchoTexto(string texto, double tamano, bool negrita)
    {
        if (string.IsNullOrEmpty(texto))
            return 0;

        int sumaMil = 0;
        foreach (char c in texto)
        {
            byte b = MapearCaracterWinAnsi(c);
            if (b == 0)
                continue;
            sumaMil += ObtenerAnchoMilHelvetica(b, negrita);
        }

        return sumaMil * tamano / 1000.0;
    }

    private static string CodificarCadenaPdfWinAnsi(string texto)
    {
        var sb = new StringBuilder(texto.Length + 16);
        foreach (char c in texto)
        {
            byte b = MapearCaracterWinAnsi(c);
            if (b == 0)
                continue;

            if (b == (byte)'\\' || b == (byte)'(' || b == (byte)')')
            {
                sb.Append('\\');
                sb.Append((char)b);
            }
            else if (b >= 32 && b <= 126)
            {
                sb.Append((char)b);
            }
            else
            {
                // Secuencia octal de 3 dígitos compatible con PDF 1.4 / WinAnsiEncoding
                sb.Append('\\');
                sb.Append((char)('0' + ((b >> 6) & 7)));
                sb.Append((char)('0' + ((b >> 3) & 7)));
                sb.Append((char)('0' + (b & 7)));
            }
        }
        return sb.ToString();
    }

    private static byte MapearCaracterWinAnsi(char c)
    {
        if (c == '\r' || c == '\n' || c == '\t')
            return (byte)' ';

        if (c >= 32 && c <= 126)
            return (byte)c;

        // Latin-1 Supplement (0xA0..0xFF): coincide exactamente con WinAnsiEncoding (incluye áéíóúüñÁÉÍÓÚÜÑ¡¿°·)
        if (c >= 0xA0 && c <= 0xFF)
            return (byte)c;

        // Caracteres Windows-1252 (0x80..0x9F) comunes en español/finanzas
        return c switch
        {
            '\u20AC' => 0x80, // €
            '\u201A' => 0x82, // ‚
            '\u201E' => 0x84, // „
            '\u2026' => 0x85, // …
            '\u2020' => 0x86, // †
            '\u2021' => 0x87, // ‡
            '\u2030' => 0x89, // ‰
            '\u2039' => 0x8B, // ‹
            '\u2018' => 0x91, // ‘
            '\u2019' => 0x92, // ’
            '\u201C' => 0x93, // “
            '\u201D' => 0x94, // ”
            '\u2022' => 0x95, // •
            '\u2013' => 0x96, // –
            '\u2014' => 0x97, // —
            '\u2122' => 0x99, // ™
            '\u203A' => 0x9B, // ›
            '\u00A0' => 0x20, // NBSP -> espacio
            _ => 0            // Omitir emojis u otros símbolos no imprimibles en WinAnsi sin generar mojibake
        };
    }

    // Anchos estándar AFM de Helvetica (unidades 1/1000 em) para ASCII + caracteres acentuados españoles.
    private static int ObtenerAnchoMilHelvetica(byte b, bool negrita)
    {
        int baseWidth = b switch
        {
            32 => 278, // espacio
            33 => 278, // !
            34 => 355, // "
            35 => 556, // #
            36 => 556, // $
            37 => 889, // %
            38 => 667, // &
            39 => 191, // '
            40 or 41 => 333, // ( )
            42 => 389, // *
            43 => 584, // +
            44 => 278, // ,
            45 => 333, // -
            46 => 278, // .
            47 => 278, // /
            >= 48 and <= 57 => 556, // 0-9
            58 or 59 => 278, // : ;
            60 or 61 or 62 => 584, // < = >
            63 => 556, // ?
            64 => 1015, // @
            65 => 667, // A
            66 => 667, // B
            67 => 722, // C
            68 => 722, // D
            69 => 667, // E
            70 => 611, // F
            71 => 778, // G
            72 => 722, // H
            73 => 278, // I
            74 => 500, // J
            75 => 667, // K
            76 => 556, // L
            77 => 833, // M
            78 => 722, // N
            79 => 778, // O
            80 => 667, // P
            81 => 778, // Q
            82 => 722, // R
            83 => 667, // S
            84 => 611, // T
            85 => 722, // U
            86 => 667, // V
            87 => 944, // W
            88 => 667, // X
            89 => 667, // Y
            90 => 611, // Z
            91 or 93 => 278, // [ ]
            92 => 278, // \
            94 => 469, // ^
            95 => 556, // _
            96 => 333, // `
            97 => 556, // a
            98 => 556, // b
            99 => 500, // c
            100 => 556, // d
            101 => 556, // e
            102 => 278, // f
            103 => 556, // g
            104 => 556, // h
            105 => 222, // i
            106 => 222, // j
            107 => 500, // k
            108 => 222, // l
            109 => 833, // m
            110 => 556, // n
            111 => 556, // o
            112 => 556, // p
            113 => 556, // q
            114 => 333, // r
            115 => 500, // s
            116 => 278, // t
            117 => 556, // u
            118 => 500, // v
            119 => 722, // w
            120 => 500, // x
            121 => 500, // y
            122 => 500, // z
            0x80 => 556, // €
            0x85 => 1000, // …
            0x95 => 350, // •
            0x96 => 556, // –
            0x97 => 1000, // —
            0xA1 => 333, // ¡
            0xB0 => 400, // °
            0xB7 => 278, // ·
            0xBF => 611, // ¿
            0xC1 => 667, // Á
            0xC9 => 667, // É
            0xCD => 278, // Í
            0xD1 => 722, // Ñ
            0xD3 => 778, // Ó
            0xDA or 0xDC => 722, // Ú Ü
            0xE1 => 556, // á
            0xE9 => 556, // é
            0xED => 278, // í
            0xF1 => 556, // ñ
            0xF3 => 556, // ó
            0xFA or 0xFC => 556, // ú ü
            _ => 556
        };

        return negrita ? (int)Math.Round(baseWidth * 1.05) : baseWidth;
    }

    // =========================================================================
    // SERIALIZACIÓN BINARIA PDF 1.4 CON XREF EXACTO Y FLATEDECODE
    // =========================================================================

    private void EscribirDocumentoPdf14(Stream salida, CancellationToken ct)
    {
        // Asignación determinista de IDs de objetos PDF:
        // 1 = Catalog, 2 = Pages, 3 = Font F1 (Helvetica), 4 = Font F2 (Helvetica-Bold), 5 = Font F3 (Helvetica-Oblique), 6 = Info
        int siguienteId = 7;

        var paginaIds = new int[_paginas.Count];
        var contenidoIds = new int[_paginas.Count];
        for (int i = 0; i < _paginas.Count; i++)
        {
            paginaIds[i] = siguienteId++;
            contenidoIds[i] = siguienteId++;
        }

        int totalObjetos = siguienteId; // 0..totalObjetos-1
        var offsets = new long[totalObjetos];

        // Cabecera PDF 1.4 con marcador binario de 4 bytes > 127
        byte[] header = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34, 0x0A, 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A];
        long pos = 0;

        void WriteBytes(byte[] data)
        {
            salida.Write(data, 0, data.Length);
            pos += data.Length;
        }

        void WriteAscii(string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            WriteBytes(b);
        }

        void WriteObj(int id, string cuerpo)
        {
            offsets[id] = pos;
            WriteAscii($"{id} 0 obj\n{cuerpo}\nendobj\n");
        }

        WriteBytes(header);

        // 1: Catalog
        WriteObj(1, "<< /Type /Catalog /Pages 2 0 R >>");

        // 2: Pages
        var kids = string.Join(" ", paginaIds.Select(id => $"{id} 0 R"));
        WriteObj(2, $"<< /Type /Pages /Count {_paginas.Count} /Kids [ {kids} ] >>");

        // 3, 4, 5: Fuentes Type1 estándar con WinAnsiEncoding
        WriteObj(3, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        WriteObj(4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
        WriteObj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Oblique /Encoding /WinAnsiEncoding >>");

        // 6: Info metadata
        string fechaPdf = _datos.FechaGeneracion.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        WriteObj(6,
            $"<< /Title ({CodificarCadenaPdfWinAnsi($"Rendición de Gastos {_datos.CodigoRendicion}")}) " +
            $"/Author ({CodificarCadenaPdfWinAnsi("INTAI S.A.C. - RendiGastos")}) " +
            $"/Creator ({CodificarCadenaPdfWinAnsi("RendiGastos .NET MAUI")}) " +
            $"/CreationDate (D:{fechaPdf}) >>");

        // Páginas y streams de contenido comprimidos con FlateDecode (zlib)
        for (int i = 0; i < _paginas.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pag = _paginas[i];

            WriteObj(paginaIds[i],
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Fmt(PageWidth)} {Fmt(PageHeight)}] " +
                $"/Resources << /Font << /F1 3 0 R /F2 4 0 R /F3 5 0 R >> >> " +
                $"/Contents {contenidoIds[i]} 0 R >>");

            byte[] crudo = Encoding.ASCII.GetBytes(pag.Stream.ToString());
            byte[] comprimido = ComprimirZlib(crudo);

            offsets[contenidoIds[i]] = pos;
            WriteAscii($"{contenidoIds[i]} 0 obj\n<< /Filter /FlateDecode /Length {comprimido.Length} >>\nstream\n");
            WriteBytes(comprimido);
            WriteAscii("\nendstream\nendobj\n");
        }

        // Tabla xref
        long xrefPos = pos;
        WriteAscii($"xref\n0 {totalObjetos}\n");
        WriteAscii("0000000000 65535 f \n");
        for (int id = 1; id < totalObjetos; id++)
        {
            WriteAscii($"{offsets[id].ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");
        }

        WriteAscii(
            $"trailer\n<< /Size {totalObjetos} /Root 1 0 R /Info 6 0 R >>\n" +
            $"startxref\n{xrefPos}\n%%EOF\n");
    }

    private static byte[] ComprimirZlib(byte[] entrada)
    {
        using var ms = new MemoryStream(entrada.Length / 2 + 64);
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(entrada, 0, entrada.Length);
        }
        return ms.ToArray();
    }
}
