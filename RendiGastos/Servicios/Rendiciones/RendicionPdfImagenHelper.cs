using RendiGastos.Modelos.Gastos;
using RendiGastos.Servicios.Gastos;
#if WINDOWS
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
#endif

namespace RendiGastos.Servicios.Rendiciones;

public sealed record EvaluacionAnexoImagenPdf(
    EstadoAnexoPdf Estado,
    string? RutaCanonizada,
    string NotaEstado);

public sealed record SegmentoImagenPdf(
    byte[] JpegBytes,
    int AnchoPx,
    int AltoPx,
    int IndiceParte,
    int TotalPartes);

/// <summary>
/// Valida y prepara imágenes de comprobantes para anexos PDF de forma secuencial y segura.
/// Reutiliza las reglas de H-001 (AlmacenamientoComprobantesServicio) y H-013 sin modificar
/// archivos originales ni crear copias permanentes.
/// </summary>
public static class RendicionPdfImagenHelper
{
    public const int AnchoMaximoAnexoPx = 1500;
    public const int AltoMaximoDecodificacionPx = 9000;

    // Área útil de imagen dentro de un anexo A4 vertical (pt) y umbrales de legibilidad efectiva.
    public const double AnchoAreaDisponibleAnexoPt = 507.0;
    public const double AltoAreaDisponibleAnexoPt = 682.0;
    public const double AnchoEfectivoMinimoLegiblePt = 210.0;
    public const double AltoMaximoUnaPaginaPx = 3400.0;
    public const double RelacionAspectoMaximaUnaPagina = 3.25;

    // Relación de aspecto máxima para 1 página y parámetros de división excepcional.
    public const double RelacionAspectoDivisionPaginas = RelacionAspectoMaximaUnaPagina;
    public const double RelacionAspectoSegmento = 2.15;
    public const double SolapeVerticalSegmento = 0.07;

    private static readonly HashSet<string> ExtensionesPermitidas = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".webp",
        ".bmp"
    };

    public static EvaluacionAnexoImagenPdf EvaluarImagenGastoParaPdf(
        Gasto gasto,
        string uidSeguro,
        AlmacenamientoComprobantesServicio almacenamiento)
    {
        if (gasto is null || !string.Equals(gasto.UsuarioId, uidSeguro, StringComparison.Ordinal))
        {
            return new EvaluacionAnexoImagenPdf(
                EstadoAnexoPdf.AccesoNoAutorizado,
                null,
                "Comprobante no autorizado para la sesión vigente.");
        }

        var comp = gasto.Comprobante;
        if (comp is not null &&
            !string.IsNullOrWhiteSpace(gasto.ComprobanteId) &&
            !string.Equals(gasto.ComprobanteId, comp.Id, StringComparison.Ordinal))
        {
            return new EvaluacionAnexoImagenPdf(
                EstadoAnexoPdf.AccesoNoAutorizado,
                null,
                "Referencia de comprobante inconsistente con el gasto.");
        }

        string? rutaCruda = comp?.ImagenRuta;
        if (string.IsNullOrWhiteSpace(rutaCruda))
        {
            return new EvaluacionAnexoImagenPdf(
                EstadoAnexoPdf.SinImagen,
                null,
                "Gasto registrado sin imagen de comprobante.");
        }

        if (almacenamiento.PerteneceADirectorioPermanenteDeOtroUsuario(rutaCruda, uidSeguro))
        {
            return new EvaluacionAnexoImagenPdf(
                EstadoAnexoPdf.AccesoNoAutorizado,
                null,
                "Ubicación de imagen no autorizada para el usuario actual.");
        }

        if (almacenamiento.EsRutaPermanenteValidaParaUsuario(rutaCruda, uidSeguro, out var rutaPerm))
        {
            return ValidarArchivoImagen(rutaPerm);
        }

        if (EsRutaPermanenteUsuarioEstructural(rutaCruda, uidSeguro, almacenamiento, out var rutaPermCandidata))
        {
            if (!File.Exists(rutaPermCandidata))
            {
                return new EvaluacionAnexoImagenPdf(
                    EstadoAnexoPdf.ArchivoNoDisponible,
                    null,
                    "Archivo de comprobante no disponible en el dispositivo.");
            }

            return ValidarArchivoImagen(rutaPermCandidata);
        }

        if (almacenamiento.EsRutaTemporalAutorizada(rutaCruda, out var rutaTemp, out bool existeTemp))
        {
            if (!existeTemp)
            {
                return new EvaluacionAnexoImagenPdf(
                    EstadoAnexoPdf.ArchivoNoDisponible,
                    null,
                    "Archivo histórico de comprobante no disponible en el dispositivo.");
            }

            return ValidarArchivoImagen(rutaTemp);
        }

        return new EvaluacionAnexoImagenPdf(
            EstadoAnexoPdf.AccesoNoAutorizado,
            null,
            "Ubicación de archivo de comprobante no autorizada.");
    }

    private static EvaluacionAnexoImagenPdf ValidarArchivoImagen(string rutaCanonizada)
    {
        if (!File.Exists(rutaCanonizada))
        {
            return new EvaluacionAnexoImagenPdf(
                EstadoAnexoPdf.ArchivoNoDisponible,
                null,
                "Archivo de comprobante no disponible en el dispositivo.");
        }

        if (!AlmacenamientoComprobantesServicio.TryValidarArchivoImagenReal(rutaCanonizada, out _, out _, out _))
        {
            return new EvaluacionAnexoImagenPdf(
                EstadoAnexoPdf.ArchivoDanado,
                null,
                "El archivo de imagen está dañado o tiene un formato no compatible.");
        }

        return new EvaluacionAnexoImagenPdf(
            EstadoAnexoPdf.Incluido,
            rutaCanonizada,
            "Comprobante verificado.");
    }

    private static bool EsRutaPermanenteUsuarioEstructural(
        string rutaCruda,
        string uidSeguro,
        AlmacenamientoComprobantesServicio almacenamiento,
        out string rutaCanonizada)
    {
        rutaCanonizada = string.Empty;
        var dirUsuario = almacenamiento.ObtenerDirectorioPermanenteUsuario(uidSeguro);
        if (string.IsNullOrWhiteSpace(dirUsuario))
            return false;

        var rutaLimpia = rutaCruda.Trim();
        if (rutaLimpia.Length == 0 ||
            rutaLimpia.IndexOf('\0') >= 0 ||
            rutaLimpia.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            rutaLimpia.StartsWith(@"\\", StringComparison.Ordinal) ||
            rutaLimpia.StartsWith("//", StringComparison.Ordinal) ||
            rutaLimpia.StartsWith(@"\??\", StringComparison.Ordinal) ||
            rutaLimpia.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            int idx = rutaLimpia.IndexOf(':');
            if (idx >= 0)
            {
                bool unidad = idx == 1 && char.IsLetter(rutaLimpia[0]);
                bool otro = rutaLimpia.IndexOf(':', idx + 1) >= 0;
                if (!unidad || otro)
                    return false;
            }
        }
        else if (rutaLimpia.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(rutaLimpia))
            return false;

        foreach (var seg in rutaLimpia.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.None))
        {
            if (seg == ".." || seg == ".")
                return false;
        }

        try
        {
            string candidato = Path.GetFullPath(rutaLimpia);
            string dirCanon = Path.GetFullPath(dirUsuario).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? padre = Path.GetDirectoryName(candidato)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var comp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(padre, dirCanon, comp))
                return false;

            string nombre = Path.GetFileName(candidato);
            string ext = Path.GetExtension(candidato);
            if (string.IsNullOrWhiteSpace(nombre) ||
                nombre.EndsWith('.') ||
                nombre.EndsWith(' ') ||
                string.IsNullOrWhiteSpace(ext) ||
                !ExtensionesPermitidas.Contains(ext))
            {
                return false;
            }

            if (Directory.Exists(dirCanon))
            {
                var dirInfo = new DirectoryInfo(dirCanon);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !string.IsNullOrEmpty(dirInfo.LinkTarget) ||
                    dirInfo.ResolveLinkTarget(returnFinalTarget: true) is not null)
                {
                    return false;
                }
            }

            if (File.Exists(candidato))
            {
                var fileInfo = new FileInfo(candidato);
                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !string.IsNullOrEmpty(fileInfo.LinkTarget) ||
                    fileInfo.ResolveLinkTarget(returnFinalTarget: true) is not null)
                {
                    return false;
                }
            }

            rutaCanonizada = candidato;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Evalúa si un comprobante requiere división excepcional en múltiples páginas A4
    /// considerando su tamaño efectivo renderizado en la página, su densidad vertical
    /// y su relación de aspecto, priorizando una página completa por comprobante cuando sea legible.
    /// </summary>
    public static bool DebeDividirComprobanteEnPaginas(int anchoPx, int altoPx)
    {
        if (anchoPx <= 0 || altoPx <= 0)
            return false;

        double ratio = (double)altoPx / anchoPx;
        if (ratio <= 1.80)
            return false;

        double escalaFit = Math.Min(AnchoAreaDisponibleAnexoPt / anchoPx, AltoAreaDisponibleAnexoPt / altoPx);
        double anchoEfectivoPt = anchoPx * escalaFit;

        // Si el ancho efectivo en una sola hoja A4 sería inferior al umbral legible (~74 mm),
        // dividir en segmentos equilibrados para preservar legibilidad sin comprimir excesivamente.
        if (anchoEfectivoPt < AnchoEfectivoMinimoLegiblePt)
            return true;

        // Comprobantes excepcionalmente largos con alta densidad vertical.
        if (altoPx > AltoMaximoUnaPaginaPx && ratio > 2.60)
            return true;

        return ratio > RelacionAspectoMaximaUnaPagina;
    }

    public static IReadOnlyList<(int YInicio, int AltoSegmento)> CalcularFranjasVerticales(int anchoPx, int altoPx)
    {
        if (anchoPx <= 0 || altoPx <= 0)
            return Array.Empty<(int, int)>();

        if (!DebeDividirComprobanteEnPaginas(anchoPx, altoPx))
            return new (int, int)[] { (0, altoPx) };

        double ratio = (double)altoPx / anchoPx;

        // Calcular primero el número mínimo de páginas equilibradas que garantice legibilidad
        // y solapamiento suficiente, evitando cualquier página final con un fragmento residual.
        double factorPaso = 1.0 - SolapeVerticalSegmento;
        int totalSegmentos = Math.Max(
            2,
            (int)Math.Ceiling((((ratio / RelacionAspectoSegmento) - 1.0) / factorPaso) + 1.0));

        // Altura idéntica para todos los segmentos con cobertura exacta [0 .. altoPx].
        double altoSegmentoExacto = altoPx / (1.0 + (totalSegmentos - 1) * factorPaso);
        int altoSegmento = Math.Clamp((int)Math.Ceiling(altoSegmentoExacto), 1, altoPx);
        double pasoExacto = totalSegmentos > 1
            ? (double)(altoPx - altoSegmento) / (totalSegmentos - 1)
            : 0.0;

        var franjas = new List<(int, int)>(totalSegmentos);
        for (int i = 0; i < totalSegmentos; i++)
        {
            int yInicio = i == totalSegmentos - 1
                ? Math.Max(0, altoPx - altoSegmento)
                : Math.Clamp((int)Math.Round(i * pasoExacto), 0, Math.Max(0, altoPx - 1));
            int altoReal = Math.Min(altoSegmento, altoPx - yInicio);
            franjas.Add((yInicio, altoReal));
        }

        return franjas;
    }

    public static async Task<IReadOnlyList<SegmentoImagenPdf>?> PrepararSegmentosJpegParaAnexoAsync(
        string rutaCanonizada,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!AlmacenamientoComprobantesServicio.TryValidarArchivoImagenReal(rutaCanonizada, out _, out long tamano, out _))
            return null;

        byte[] bytesArchivo;
        try
        {
            await using var fs = new FileStream(
                rutaCanonizada,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (fs.Length < AlmacenamientoComprobantesServicio.TamanoMinimoComprobanteBytes ||
                fs.Length > AlmacenamientoComprobantesServicio.TamanoMaximoComprobanteBytes)
            {
                return null;
            }

            int cap = (int)Math.Min(Math.Max(fs.Length, tamano), AlmacenamientoComprobantesServicio.TamanoMaximoComprobanteBytes);
            using var ms = new MemoryStream(cap);
            var buf = new byte[81920];
            long total = 0;
            int leidos;
            while ((leidos = await fs.ReadAsync(buf.AsMemory(0, buf.Length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += leidos;
                if (total > AlmacenamientoComprobantesServicio.TamanoMaximoComprobanteBytes)
                    return null;
                ms.Write(buf, 0, leidos);
            }

            if (total < AlmacenamientoComprobantesServicio.TamanoMinimoComprobanteBytes)
                return null;

            bytesArchivo = ms.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

#if ANDROID
        return await PrepararSegmentosAndroidAsync(bytesArchivo, rutaCanonizada, cancellationToken).ConfigureAwait(false);
#elif WINDOWS
        return await PrepararSegmentosWindowsAsync(bytesArchivo, cancellationToken).ConfigureAwait(false);
#else
        await Task.CompletedTask;
        return null;
#endif
    }

#if ANDROID
    private static Task<IReadOnlyList<SegmentoImagenPdf>?> PrepararSegmentosAndroidAsync(
        byte[] bytesArchivo,
        string rutaCanonizada,
        CancellationToken cancellationToken)
    {
        return Task.Run<IReadOnlyList<SegmentoImagenPdf>?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            Android.Graphics.Bitmap? bitmapBase = null;
            Android.Graphics.Bitmap? bitmapRotado = null;
            Android.Graphics.Bitmap? bitmapEscalado = null;
            try
            {
                using var bounds = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };
                Android.Graphics.BitmapFactory.DecodeByteArray(bytesArchivo, 0, bytesArchivo.Length, bounds);

                int anchoOrig = bounds.OutWidth;
                int altoOrig = bounds.OutHeight;
                if (anchoOrig <= 0 || altoOrig <= 0 ||
                    anchoOrig > AlmacenamientoComprobantesServicio.DimensionMaximaPixeles ||
                    altoOrig > AlmacenamientoComprobantesServicio.DimensionMaximaPixeles ||
                    (long)anchoOrig * altoOrig > AlmacenamientoComprobantesServicio.PixelesMaximosTotales)
                {
                    return null;
                }

                int sampleSize = 1;
                while (anchoOrig / (sampleSize * 2) >= AnchoMaximoAnexoPx &&
                       altoOrig / (sampleSize * 2) >= AnchoMaximoAnexoPx)
                {
                    sampleSize *= 2;
                }

                while (Math.Max(anchoOrig, altoOrig) / sampleSize > AltoMaximoDecodificacionPx)
                {
                    sampleSize *= 2;
                }

                cancellationToken.ThrowIfCancellationRequested();

                using var opts = new Android.Graphics.BitmapFactory.Options
                {
                    InSampleSize = Math.Max(1, sampleSize),
                    InPreferredConfig = Android.Graphics.Bitmap.Config.Argb8888
                };

                bitmapBase = Android.Graphics.BitmapFactory.DecodeByteArray(bytesArchivo, 0, bytesArchivo.Length, opts);
                if (bitmapBase is null || bitmapBase.Width <= 0 || bitmapBase.Height <= 0)
                    return null;

                Android.Graphics.Bitmap actual = bitmapBase;
                int rotacion = LeerRotacionExifAndroid(rutaCanonizada);
                if (rotacion != 0)
                {
                    using var matrix = new Android.Graphics.Matrix();
                    matrix.PostRotate(rotacion);
                    bitmapRotado = Android.Graphics.Bitmap.CreateBitmap(actual, 0, 0, actual.Width, actual.Height, matrix, true);
                    if (bitmapRotado is not null && !ReferenceEquals(bitmapRotado, actual))
                    {
                        actual = bitmapRotado;
                    }
                }

                if (actual.Width > AnchoMaximoAnexoPx)
                {
                    double factor = (double)AnchoMaximoAnexoPx / actual.Width;
                    int nuevoAncho = AnchoMaximoAnexoPx;
                    int nuevoAlto = Math.Max(1, (int)Math.Round(actual.Height * factor));
                    bitmapEscalado = Android.Graphics.Bitmap.CreateScaledBitmap(actual, nuevoAncho, nuevoAlto, true);
                    if (bitmapEscalado is not null)
                    {
                        actual = bitmapEscalado;
                    }
                }

                var franjas = CalcularFranjasVerticales(actual.Width, actual.Height);
                if (franjas.Count == 0)
                    return null;

                var resultado = new List<SegmentoImagenPdf>(franjas.Count);
                for (int i = 0; i < franjas.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (yInicio, altoSeg) = franjas[i];

                    Android.Graphics.Bitmap? recorte = null;
                    try
                    {
                        Android.Graphics.Bitmap objetivo = actual;
                        if (franjas.Count > 1)
                        {
                            recorte = Android.Graphics.Bitmap.CreateBitmap(actual, 0, yInicio, actual.Width, altoSeg);
                            if (recorte is null)
                                return null;
                            objetivo = recorte;
                        }

                        // Aplanar sobre fondo blanco para evitar transparencia negra en PNG/WEBP convertidos a JPEG.
                        using var plano = Android.Graphics.Bitmap.CreateBitmap(
                            objetivo.Width,
                            objetivo.Height,
                            Android.Graphics.Bitmap.Config.Rgb565!);
                        using (var canvas = new Android.Graphics.Canvas(plano))
                        {
                            canvas.DrawColor(Android.Graphics.Color.White);
                            canvas.DrawBitmap(objetivo, 0f, 0f, null);
                        }

                        using var msOut = new MemoryStream();
                        if (!plano.Compress(Android.Graphics.Bitmap.CompressFormat.Jpeg!, 88, msOut) || msOut.Length < 12)
                            return null;

                        resultado.Add(new SegmentoImagenPdf(
                            msOut.ToArray(),
                            plano.Width,
                            plano.Height,
                            i + 1,
                            franjas.Count));
                    }
                    finally
                    {
                        if (recorte is not null)
                        {
                            recorte.Recycle();
                            recorte.Dispose();
                        }
                    }
                }

                return resultado;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (bitmapEscalado is not null && !ReferenceEquals(bitmapEscalado, bitmapRotado) && !ReferenceEquals(bitmapEscalado, bitmapBase))
                {
                    bitmapEscalado.Recycle();
                    bitmapEscalado.Dispose();
                }

                if (bitmapRotado is not null && !ReferenceEquals(bitmapRotado, bitmapBase))
                {
                    bitmapRotado.Recycle();
                    bitmapRotado.Dispose();
                }

                if (bitmapBase is not null)
                {
                    bitmapBase.Recycle();
                    bitmapBase.Dispose();
                }
            }
        }, cancellationToken);
    }

    private static int LeerRotacionExifAndroid(string rutaArchivo)
    {
        try
        {
            using var exif = new Android.Media.ExifInterface(rutaArchivo);
            int orientacion = exif.GetAttributeInt(
                Android.Media.ExifInterface.TagOrientation,
                (int)Android.Media.Orientation.Normal);

            return orientacion switch
            {
                (int)Android.Media.Orientation.Rotate90 => 90,
                (int)Android.Media.Orientation.Rotate180 => 180,
                (int)Android.Media.Orientation.Rotate270 => 270,
                _ => 0
            };
        }
        catch
        {
            return 0;
        }
    }
#endif

#if WINDOWS
    private static async Task<IReadOnlyList<SegmentoImagenPdf>?> PrepararSegmentosWindowsAsync(
        byte[] bytesArchivo,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var streamOrigen = new InMemoryRandomAccessStream();
            await streamOrigen.WriteAsync(bytesArchivo.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
            streamOrigen.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(streamOrigen).AsTask(cancellationToken).ConfigureAwait(false);
            uint anchoOrig = decoder.PixelWidth;
            uint altoOrig = decoder.PixelHeight;
            if (anchoOrig == 0 || altoOrig == 0 ||
                anchoOrig > AlmacenamientoComprobantesServicio.DimensionMaximaPixeles ||
                altoOrig > AlmacenamientoComprobantesServicio.DimensionMaximaPixeles ||
                (ulong)anchoOrig * altoOrig > (ulong)AlmacenamientoComprobantesServicio.PixelesMaximosTotales)
            {
                return null;
            }

            uint anchoOrientado = decoder.OrientedPixelWidth > 0 ? decoder.OrientedPixelWidth : anchoOrig;
            uint altoOrientado = decoder.OrientedPixelHeight > 0 ? decoder.OrientedPixelHeight : altoOrig;

            double escalaAncho = anchoOrientado > (uint)AnchoMaximoAnexoPx
                ? (double)AnchoMaximoAnexoPx / anchoOrientado
                : 1.0;
            double escalaAlto = altoOrientado > (uint)AltoMaximoDecodificacionPx
                ? (double)AltoMaximoDecodificacionPx / altoOrientado
                : 1.0;
            double escala = Math.Min(escalaAncho, escalaAlto);

            uint scaledRawW = Math.Max(1u, (uint)Math.Round(anchoOrig * escala));
            uint scaledRawH = Math.Max(1u, (uint)Math.Round(altoOrig * escala));

            var transform = new BitmapTransform
            {
                ScaledWidth = scaledRawW,
                ScaledHeight = scaledRawH,
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            var pixelProvider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(cancellationToken).ConfigureAwait(false);

            byte[] bgra = pixelProvider.DetachPixelData();
            bool intercambioEjes = anchoOrientado != anchoOrig && altoOrientado != altoOrig &&
                                   anchoOrientado == altoOrig && altoOrientado == anchoOrig;
            int anchoFinal = (int)(intercambioEjes ? scaledRawH : scaledRawW);
            int altoFinal = (int)(intercambioEjes ? scaledRawW : scaledRawH);

            if (anchoFinal <= 0 || altoFinal <= 0 || bgra.Length < anchoFinal * altoFinal * 4)
                return null;

            // Aplanar canal alfa sobre fondo blanco para garantizar legibilidad en JPEG.
            for (int p = 0; p < bgra.Length; p += 4)
            {
                byte a = bgra[p + 3];
                if (a < 255)
                {
                    int inv = 255 - a;
                    bgra[p] = (byte)((bgra[p] * a + 255 * inv) / 255);
                    bgra[p + 1] = (byte)((bgra[p + 1] * a + 255 * inv) / 255);
                    bgra[p + 2] = (byte)((bgra[p + 2] * a + 255 * inv) / 255);
                    bgra[p + 3] = 255;
                }
            }

            var franjas = CalcularFranjasVerticales(anchoFinal, altoFinal);
            if (franjas.Count == 0)
                return null;

            var resultado = new List<SegmentoImagenPdf>(franjas.Count);
            int stride = anchoFinal * 4;

            for (int i = 0; i < franjas.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (yInicio, altoSeg) = franjas[i];
                if (yInicio < 0 || altoSeg <= 0 || yInicio + altoSeg > altoFinal)
                    return null;

                byte[] sliceBytes;
                if (franjas.Count == 1)
                {
                    sliceBytes = bgra;
                }
                else
                {
                    sliceBytes = new byte[stride * altoSeg];
                    System.Buffer.BlockCopy(bgra, yInicio * stride, sliceBytes, 0, sliceBytes.Length);
                }

                using var streamOut = new InMemoryRandomAccessStream();
                var propSet = new BitmapPropertySet
                {
                    ["ImageQuality"] = new BitmapTypedValue(0.88f, Windows.Foundation.PropertyType.Single)
                };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, streamOut, propSet)
                    .AsTask(cancellationToken).ConfigureAwait(false);
                encoder.SetPixelData(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore,
                    (uint)anchoFinal,
                    (uint)altoSeg,
                    96,
                    96,
                    sliceBytes);
                await encoder.FlushAsync().AsTask(cancellationToken).ConfigureAwait(false);

                ulong tam = streamOut.Size;
                if (tam < 12 || tam > (ulong)AlmacenamientoComprobantesServicio.TamanoMaximoComprobanteBytes)
                    return null;

                streamOut.Seek(0);
                var jpeg = new byte[tam];
                await streamOut.ReadAsync(jpeg.AsBuffer(), (uint)tam, InputStreamOptions.None)
                    .AsTask(cancellationToken).ConfigureAwait(false);

                resultado.Add(new SegmentoImagenPdf(jpeg, anchoFinal, altoSeg, i + 1, franjas.Count));
            }

            return resultado;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
#endif
}
