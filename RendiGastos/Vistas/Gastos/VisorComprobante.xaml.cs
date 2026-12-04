using System.Threading;
using Microsoft.Maui.ApplicationModel;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
#if WINDOWS
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
#endif

namespace RendiGastos.Vistas.Gastos;

public enum EstadoAccesoComprobante
{
    Autorizado,
    SesionInvalida,
    GastoNoDisponible,
    SinImagen,
    ArchivoInexistente,
    ArchivoDanado,
    AccesoRechazado
}

public sealed record ResultadoAccesoComprobante(
    EstadoAccesoComprobante Estado,
    string? RutaCanonizada,
    string? TituloEstado,
    string? MensajeEstado);

public sealed record ImagenDecodificadaSegura(
    byte[] Bytes,
    int Ancho,
    int Alto);

/// <summary>
/// Reglas puras y verificables de seguridad, decodificación acotada y geometría
/// de zoom/desplazamiento del visor de comprobantes (H-013).
/// Reutiliza las validaciones existentes de H-001 (AlmacenamientoComprobantesServicio).
/// </summary>
public static class VisorComprobanteSeguridad
{
    public const double ZoomMinimo = 1.0;
    public const double ZoomMaximo = 4.0;
    public const double PasoZoomBoton = 0.5;
    public const double PasoZoomRueda = 0.25;
    public const int BordeMaximoDecodificacionVisorPx = 2048;
    public const int BordeMaximoMiniaturaPx = 512;

    private static readonly HashSet<string> ExtensionesPermitidas = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".webp",
        ".bmp"
    };

    public static ResultadoAccesoComprobante EvaluarAccesoComprobante(
        Gasto? gasto,
        string? uidSesion,
        string? comprobanteIdEsperado,
        AlmacenamientoComprobantesServicio almacenamiento)
    {
        if (almacenamiento is null)
            throw new ArgumentNullException(nameof(almacenamiento));

        if (!AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uidSesion, out var uidSeguro))
        {
            return new ResultadoAccesoComprobante(
                EstadoAccesoComprobante.SesionInvalida,
                null,
                "Sesión no disponible",
                "Inicia sesión nuevamente para consultar tus comprobantes.");
        }

        if (gasto is null || !string.Equals(gasto.UsuarioId, uidSeguro, StringComparison.Ordinal))
        {
            return new ResultadoAccesoComprobante(
                EstadoAccesoComprobante.GastoNoDisponible,
                null,
                "Comprobante no disponible",
                "El comprobante solicitado no está disponible para tu sesión actual.");
        }

        var comprobante = gasto.Comprobante;
        if (comprobante is not null)
        {
            if (!string.IsNullOrWhiteSpace(gasto.ComprobanteId) &&
                !string.Equals(gasto.ComprobanteId, comprobante.Id, StringComparison.Ordinal))
            {
                return new ResultadoAccesoComprobante(
                    EstadoAccesoComprobante.AccesoRechazado,
                    null,
                    "Comprobante no disponible",
                    "La referencia del comprobante no coincide con el gasto seleccionado.");
            }

            if (!string.IsNullOrWhiteSpace(comprobanteIdEsperado) &&
                !string.Equals(comprobanteIdEsperado.Trim(), comprobante.Id, StringComparison.Ordinal))
            {
                return new ResultadoAccesoComprobante(
                    EstadoAccesoComprobante.AccesoRechazado,
                    null,
                    "Comprobante no disponible",
                    "El comprobante solicitado no corresponde al gasto seleccionado.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(comprobanteIdEsperado) &&
                 !string.IsNullOrWhiteSpace(gasto.ComprobanteId) &&
                 !string.Equals(comprobanteIdEsperado.Trim(), gasto.ComprobanteId, StringComparison.Ordinal))
        {
            return new ResultadoAccesoComprobante(
                EstadoAccesoComprobante.AccesoRechazado,
                null,
                "Comprobante no disponible",
                "El comprobante solicitado no corresponde al gasto seleccionado.");
        }

        string? rutaCruda = comprobante?.ImagenRuta;
        if (string.IsNullOrWhiteSpace(rutaCruda))
        {
            return new ResultadoAccesoComprobante(
                EstadoAccesoComprobante.SinImagen,
                null,
                "Sin imagen asociada",
                "Este gasto no tiene una imagen de comprobante asociada.");
        }

        // Bloquear explícitamente rutas de almacenamiento permanente pertenecientes a otro UID.
        if (almacenamiento.PerteneceADirectorioPermanenteDeOtroUsuario(rutaCruda, uidSeguro))
        {
            return new ResultadoAccesoComprobante(
                EstadoAccesoComprobante.AccesoRechazado,
                null,
                "Comprobante no disponible",
                "El comprobante solicitado no está disponible para tu sesión actual.");
        }

        // 1. Ruta permanente válida y existente del usuario actual.
        if (almacenamiento.EsRutaPermanenteValidaParaUsuario(rutaCruda, uidSeguro, out var rutaPermanente))
        {
            return ValidarContenidoImagenAutorizada(rutaPermanente);
        }

        // 2. Ruta permanente estructuralmente válida del usuario cuyo archivo ya no existe o excede límites.
        if (EsRutaPermanenteUsuarioFaltante(rutaCruda, uidSeguro, almacenamiento, out var rutaPermCandidata))
        {
            if (!File.Exists(rutaPermCandidata))
            {
                return new ResultadoAccesoComprobante(
                    EstadoAccesoComprobante.ArchivoInexistente,
                    null,
                    "Imagen no disponible",
                    "El archivo del comprobante ya no está disponible en el dispositivo. Los datos del gasto y sus importes se conservan intactos.");
            }

            return ValidarContenidoImagenAutorizada(rutaPermCandidata);
        }

        // 3. Ruta temporal autorizada de Scanit (histórico pendiente de migración o archivo ausente).
        if (almacenamiento.EsRutaTemporalAutorizada(rutaCruda, out var rutaTemporal, out bool archivoExiste))
        {
            if (!archivoExiste)
            {
                return new ResultadoAccesoComprobante(
                    EstadoAccesoComprobante.ArchivoInexistente,
                    null,
                    "Archivo histórico no disponible",
                    "La imagen histórica de este comprobante ya no está disponible en el dispositivo. Los datos del gasto y sus importes se conservan intactos.");
            }

            // Revalidar con existencia estricta para rechazar enlaces/reparse points o tamaños fuera de rango.
            return ValidarContenidoImagenAutorizada(rutaTemporal);
        }

        // 4. Cualquier otra ruta (traversal, UNC, ADS, externa, enlace o formato no permitido).
        return new ResultadoAccesoComprobante(
            EstadoAccesoComprobante.AccesoRechazado,
            null,
            "Comprobante no disponible",
            "No se puede abrir este comprobante porque su ubicación no está autorizada.");
    }

    private static ResultadoAccesoComprobante ValidarContenidoImagenAutorizada(string rutaCanonizada)
    {
        if (!File.Exists(rutaCanonizada))
        {
            return new ResultadoAccesoComprobante(
                EstadoAccesoComprobante.ArchivoInexistente,
                null,
                "Imagen no disponible",
                "El archivo del comprobante ya no está disponible en el dispositivo. Los datos del gasto y sus importes se conservan intactos.");
        }

        if (!AlmacenamientoComprobantesServicio.TryValidarArchivoImagenReal(rutaCanonizada, out _, out _, out _))
        {
            return new ResultadoAccesoComprobante(
                EstadoAccesoComprobante.ArchivoDanado,
                null,
                "No se pudo abrir la imagen",
                "El archivo del comprobante está dañado o tiene un formato no compatible. Los datos del gasto se conservan intactos.");
        }

        return new ResultadoAccesoComprobante(
            EstadoAccesoComprobante.Autorizado,
            rutaCanonizada,
            null,
            null);
    }

    private static bool EsRutaPermanenteUsuarioFaltante(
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
            int idxDosPuntos = rutaLimpia.IndexOf(':');
            if (idxDosPuntos >= 0)
            {
                bool unidadValida = idxDosPuntos == 1 && char.IsLetter(rutaLimpia[0]);
                bool otroDosPuntos = rutaLimpia.IndexOf(':', idxDosPuntos + 1) >= 0;
                if (!unidadValida || otroDosPuntos)
                    return false;
            }
        }
        else if (rutaLimpia.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(rutaLimpia))
            return false;

        var segmentos = rutaLimpia.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.None);
        foreach (var seg in segmentos)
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

    public static double AcotarZoom(double zoom)
    {
        if (double.IsNaN(zoom) || double.IsInfinity(zoom))
            return ZoomMinimo;

        return Math.Clamp(zoom, ZoomMinimo, ZoomMaximo);
    }

    public static (int Ancho, int Alto) CalcularDimensionesDecodificacionSegura(
        int anchoOriginal,
        int altoOriginal,
        int bordeMaximo = BordeMaximoDecodificacionVisorPx)
    {
        if (anchoOriginal <= 0 || altoOriginal <= 0 || bordeMaximo <= 0)
            return (0, 0);

        int maxDim = Math.Max(anchoOriginal, altoOriginal);
        if (maxDim <= bordeMaximo)
            return (anchoOriginal, altoOriginal);

        double escala = (double)bordeMaximo / maxDim;
        int ancho = Math.Max(1, (int)Math.Round(anchoOriginal * escala));
        int alto = Math.Max(1, (int)Math.Round(altoOriginal * escala));
        return (ancho, alto);
    }

    public static (double Tx, double Ty) AcotarDesplazamiento(
        double tx,
        double ty,
        double viewportAncho,
        double viewportAlto,
        int imagenAncho,
        int imagenAlto,
        double zoom)
    {
        double zoomSeguro = AcotarZoom(zoom);
        if (zoomSeguro <= ZoomMinimo + 0.001 ||
            viewportAncho <= 0 || viewportAlto <= 0 ||
            imagenAncho <= 0 || imagenAlto <= 0)
        {
            return (0, 0);
        }

        double escalaAjuste = Math.Min(viewportAncho / imagenAncho, viewportAlto / imagenAlto);
        double anchoAjustado = imagenAncho * escalaAjuste;
        double altoAjustado = imagenAlto * escalaAjuste;

        double maxX = Math.Max(0, (anchoAjustado * zoomSeguro - viewportAncho) / 2.0);
        double maxY = Math.Max(0, (altoAjustado * zoomSeguro - viewportAlto) / 2.0);

        double txClamped = double.IsNaN(tx) || double.IsInfinity(tx) ? 0 : Math.Clamp(tx, -maxX, maxX);
        double tyClamped = double.IsNaN(ty) || double.IsInfinity(ty) ? 0 : Math.Clamp(ty, -maxY, maxY);
        return (txClamped, tyClamped);
    }

    public static async Task<ImagenDecodificadaSegura?> CargarYDecodificarImagenSeguraAsync(
        string rutaCanonizada,
        int bordeMaximoPx,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rutaCanonizada))
            return null;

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

            int capacidad = (int)Math.Min(Math.Max(fs.Length, tamano), AlmacenamientoComprobantesServicio.TamanoMaximoComprobanteBytes);
            using var ms = new MemoryStream(capacidad);
            var buffer = new byte[81920];
            long totalLeido = 0;
            int leidos;
            while ((leidos = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                totalLeido += leidos;
                if (totalLeido > AlmacenamientoComprobantesServicio.TamanoMaximoComprobanteBytes)
                    return null;

                ms.Write(buffer, 0, leidos);
            }

            if (totalLeido < AlmacenamientoComprobantesServicio.TamanoMinimoComprobanteBytes)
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
        return await DecodificarAndroidSeguroAsync(bytesArchivo, rutaCanonizada, bordeMaximoPx, cancellationToken).ConfigureAwait(false);
#elif WINDOWS
        return await DecodificarWindowsSeguroAsync(bytesArchivo, bordeMaximoPx, cancellationToken).ConfigureAwait(false);
#else
        return new ImagenDecodificadaSegura(bytesArchivo, 1000, 1000);
#endif
    }

#if ANDROID
    private static Task<ImagenDecodificadaSegura?> DecodificarAndroidSeguroAsync(
        byte[] bytesArchivo,
        string rutaCanonizada,
        int bordeMaximoPx,
        CancellationToken cancellationToken)
    {
        return Task.Run<ImagenDecodificadaSegura?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            Android.Graphics.Bitmap? bitmap = null;
            Android.Graphics.Bitmap? bitmapRotado = null;
            try
            {
                using var bounds = new Android.Graphics.BitmapFactory.Options
                {
                    InJustDecodeBounds = true
                };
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

                int maxDim = Math.Max(anchoOrig, altoOrig);
                int sampleSize = 1;
                while (maxDim / (sampleSize * 2) >= bordeMaximoPx)
                {
                    sampleSize *= 2;
                }

                if (maxDim / sampleSize > bordeMaximoPx)
                {
                    sampleSize *= 2;
                }

                cancellationToken.ThrowIfCancellationRequested();

                using var decodeOpts = new Android.Graphics.BitmapFactory.Options
                {
                    InSampleSize = Math.Max(1, sampleSize),
                    InPreferredConfig = Android.Graphics.Bitmap.Config.Argb8888
                };

                bitmap = Android.Graphics.BitmapFactory.DecodeByteArray(bytesArchivo, 0, bytesArchivo.Length, decodeOpts);
                if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
                    return null;

                int rotacionGrados = LeerRotacionExifAndroid(rutaCanonizada);
                Android.Graphics.Bitmap bitmapFinal = bitmap;

                if (rotacionGrados != 0)
                {
                    using var matrix = new Android.Graphics.Matrix();
                    matrix.PostRotate(rotacionGrados);
                    bitmapRotado = Android.Graphics.Bitmap.CreateBitmap(bitmap, 0, 0, bitmap.Width, bitmap.Height, matrix, true);
                    if (bitmapRotado is not null && !ReferenceEquals(bitmapRotado, bitmap))
                    {
                        bitmapFinal = bitmapRotado;
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();

                int anchoFinal = bitmapFinal.Width;
                int altoFinal = bitmapFinal.Height;

                // Si no requirió reescalado ni rotación y ya es compacto, devolver bytes originales sin recomprimir.
                if (sampleSize == 1 && rotacionGrados == 0 && Math.Max(anchoFinal, altoFinal) <= bordeMaximoPx)
                {
                    return new ImagenDecodificadaSegura(bytesArchivo, anchoFinal, altoFinal);
                }

                using var salida = new MemoryStream();
                bool ok = bitmapFinal.Compress(Android.Graphics.Bitmap.CompressFormat.Jpeg!, 92, salida);
                if (!ok || salida.Length < AlmacenamientoComprobantesServicio.TamanoMinimoComprobanteBytes)
                    return null;

                return new ImagenDecodificadaSegura(salida.ToArray(), anchoFinal, altoFinal);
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
                if (bitmapRotado is not null && !ReferenceEquals(bitmapRotado, bitmap))
                {
                    bitmapRotado.Recycle();
                    bitmapRotado.Dispose();
                }

                if (bitmap is not null)
                {
                    bitmap.Recycle();
                    bitmap.Dispose();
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
    private static async Task<ImagenDecodificadaSegura?> DecodificarWindowsSeguroAsync(
        byte[] bytesArchivo,
        int bordeMaximoPx,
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

            var (anchoObjetivo, altoObjetivo) = CalcularDimensionesDecodificacionSegura(
                (int)anchoOrig,
                (int)altoOrig,
                bordeMaximoPx);

            if (anchoObjetivo <= 0 || altoObjetivo <= 0)
                return null;

            bool necesitaReescalar = anchoObjetivo < (int)anchoOrig || altoObjetivo < (int)altoOrig;
            bool tieneRotacionExif = anchoOrientado != anchoOrig || altoOrientado != altoOrig;

            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)anchoObjetivo,
                ScaledHeight = (uint)altoObjetivo,
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            // Decodificar píxeles verifica integridad real del archivo y acota el consumo de memoria.
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(cancellationToken).ConfigureAwait(false);

            if (softwareBitmap is null || softwareBitmap.PixelWidth <= 0 || softwareBitmap.PixelHeight <= 0)
                return null;

            cancellationToken.ThrowIfCancellationRequested();

            int anchoFinal = softwareBitmap.PixelWidth;
            int altoFinal = softwareBitmap.PixelHeight;

            if (!necesitaReescalar && !tieneRotacionExif)
            {
                return new ImagenDecodificadaSegura(bytesArchivo, anchoFinal, altoFinal);
            }

            using var streamDestino = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, streamDestino)
                .AsTask(cancellationToken).ConfigureAwait(false);
            encoder.SetSoftwareBitmap(softwareBitmap);
            await encoder.FlushAsync().AsTask(cancellationToken).ConfigureAwait(false);

            ulong tamSalida = streamDestino.Size;
            if (tamSalida < AlmacenamientoComprobantesServicio.TamanoMinimoComprobanteBytes ||
                tamSalida > AlmacenamientoComprobantesServicio.TamanoMaximoComprobanteBytes)
            {
                return null;
            }

            streamDestino.Seek(0);
            var salida = new byte[tamSalida];
            await streamDestino.ReadAsync(salida.AsBuffer(), (uint)tamSalida, InputStreamOptions.None)
                .AsTask(cancellationToken).ConfigureAwait(false);

            return new ImagenDecodificadaSegura(salida, anchoFinal, altoFinal);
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

[QueryProperty(nameof(GastoId), "gastoId")]
[QueryProperty(nameof(ComprobanteId), "comprobanteId")]
public partial class VisorComprobante : ContentPage
{
    public const string RutaNavegacion = "VisorComprobante";

    private readonly IGastoServicio _gastoServicio;
    private readonly AlmacenamientoComprobantesServicio _almacenamientoComprobantes;
    private AutenticacionServicio? _authSuscrito;
    private CancellationTokenSource? _ctsCarga;

    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _solicitudCargaId;
    private bool _navegando;
    private bool _imagenCargada;

    private byte[]? _bytesImagenActual;
    private int _imagenAnchoNatural;
    private int _imagenAltoNatural;

    private double _zoomActual = VisorComprobanteSeguridad.ZoomMinimo;
    private double _txActual;
    private double _tyActual;

    private bool _pinchEnCurso;
#if !WINDOWS
    private double _zoomInicioPinch = VisorComprobanteSeguridad.ZoomMinimo;
    private double _txInicioPan;
    private double _tyInicioPan;
#endif

#if WINDOWS
    private UIElement? _winViewportElement;
    private bool _winArrastrando;
    private uint _winPointerId;
    private double _winInicioX;
    private double _winInicioY;
    private double _winTxInicio;
    private double _winTyInicio;
#endif

    public string? GastoId { get; set; }
    public string? ComprobanteId { get; set; }

    public VisorComprobante(
        IGastoServicio gastoServicio,
        AlmacenamientoComprobantesServicio almacenamientoComprobantes)
    {
        InitializeComponent();
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));
        _almacenamientoComprobantes = almacenamientoComprobantes ?? throw new ArgumentNullException(nameof(almacenamientoComprobantes));

        ConfigurarInteraccionPorPlataforma();

        Loaded += OnVisorLoaded;
        Unloaded += OnVisorUnloaded;
    }

    private void ConfigurarInteraccionPorPlataforma()
    {
#if WINDOWS
        LblAyudaGestos.Text = "Usa los botones o la rueda del ratón para ampliar y arrastra para mover.";
        ViewportComprobante.HandlerChanged += OnViewportHandlerChanged;
        ViewportComprobante.HandlerChanging += OnViewportHandlerChanging;
#else
        LblAyudaGestos.Text = "Pellizca para ampliar, arrastra para mover o usa los botones.";

        var pinch = new PinchGestureRecognizer();
        pinch.PinchUpdated += OnPinchUpdated;
        ViewportComprobante.GestureRecognizers.Add(pinch);

        var pan = new PanGestureRecognizer();
        pan.PanUpdated += OnPanUpdated;
        ViewportComprobante.GestureRecognizers.Add(pan);
#endif

        var dobleToque = new TapGestureRecognizer { NumberOfTapsRequired = 2 };
        dobleToque.Tapped += OnDobleToqueViewport;
        ViewportComprobante.GestureRecognizers.Add(dobleToque);
    }

    private void OnVisorLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
#if WINDOWS
        ConectarEventosNativosWindows();
#endif
    }

    private void OnVisorUnloaded(object? sender, EventArgs e)
    {
        DesuscribirCambiosSesion();
        CancelarCargaActiva();
        LiberarRecursosImagen();
#if WINDOWS
        DesconectarEventosNativosWindows();
#endif
    }

    private IAutenticacionServicio? ObtenerServicioAutenticacion()
    {
        return Handler?.MauiContext?.Services.GetService<IAutenticacionServicio>()
               ?? IPlatformApplication.Current?.Services?.GetService<IAutenticacionServicio>()
               ?? AutenticacionServicio.InstanciaActiva;
    }

    private void SuscribirCambiosSesion()
    {
        var authConcreto = ObtenerServicioAutenticacion() as AutenticacionServicio
                           ?? AutenticacionServicio.InstanciaActiva;
        if (authConcreto is null || ReferenceEquals(_authSuscrito, authConcreto))
            return;

        DesuscribirCambiosSesion();
        _authSuscrito = authConcreto;
        _authSuscrito.SesionCambiada += OnSesionCambiada;
    }

    private void DesuscribirCambiosSesion()
    {
        if (_authSuscrito is not null)
        {
            _authSuscrito.SesionCambiada -= OnSesionCambiada;
            _authSuscrito = null;
        }
    }

    private (long Generacion, string? Uid) ObtenerInstantaneaSesion()
    {
        var auth = ObtenerServicioAutenticacion();
        if (auth is AutenticacionServicio authConcreto)
        {
            var (generacion, uid) = authConcreto.ObtenerInstantaneaSesion();
            return (generacion, AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uid, out var uidSeguro) ? uidSeguro : null);
        }

        var uidActual = auth?.ObtenerUidActual();
        return (0, AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uidActual, out var uidNorm) ? uidNorm : null);
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (!AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uidEsperado, out var uidSeguro))
            return false;

        var auth = ObtenerServicioAutenticacion();
        if (auth is AutenticacionServicio authConcreto)
            return authConcreto.EsSesionVigente(generacionEsperada, uidSeguro);

        return string.Equals(auth?.ObtenerUidActual(), uidSeguro, StringComparison.Ordinal);
    }

    private bool EsCargaVigente(long generacionEsperada, string uidEsperado, long solicitudId, CancellationToken ct)
    {
        return !ct.IsCancellationRequested &&
               solicitudId == Volatile.Read(ref _solicitudCargaId) &&
               EsSesionVigente(generacionEsperada, uidEsperado);
    }

    private void CancelarCargaActiva()
    {
        Interlocked.Increment(ref _solicitudCargaId);
        var anterior = Interlocked.Exchange(ref _ctsCarga, null);
        if (anterior is not null)
        {
            try { anterior.Cancel(); } catch { }
            try { anterior.Dispose(); } catch { }
        }
    }

    private void LiberarRecursosImagen()
    {
        _imagenCargada = false;
        _bytesImagenActual = null;
        _imagenAnchoNatural = 0;
        _imagenAltoNatural = 0;
        _zoomActual = VisorComprobanteSeguridad.ZoomMinimo;
        _txActual = 0;
        _tyActual = 0;
        _pinchEnCurso = false;

        ImgComprobante.Source = null;
        ImgComprobante.IsVisible = false;
        ImgComprobante.Scale = VisorComprobanteSeguridad.ZoomMinimo;
        ImgComprobante.TranslationX = 0;
        ImgComprobante.TranslationY = 0;

        BadgePorcentajeZoom.IsVisible = false;
        BarraControlesZoom.IsVisible = false;
    }

    private void OnSesionCambiada()
    {
        CancelarCargaActiva();

        MainThread.BeginInvokeOnMainThread(async () =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = uid;
                LiberarRecursosImagen();
                MostrarEstadoInformativo(
                    "🔒",
                    "Sesión cerrada o modificada",
                    "El visor se ha cerrado por seguridad debido a un cambio de sesión.");

                if (Shell.Current is not null &&
                    ReferenceEquals(Shell.Current.CurrentPage, this) &&
                    !_navegando)
                {
                    _navegando = true;
                    try
                    {
                        await Shell.Current.GoToAsync("..", animate: false);
                    }
                    catch
                    {
                        // Si AppShell ya limpió la pila privada, ignorar transición redundante.
                    }
                    finally
                    {
                        _navegando = false;
                    }
                }
            }
        });
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;
        SuscribirCambiosSesion();
#if WINDOWS
        ConectarEventosNativosWindows();
#endif

        CancelarCargaActiva();
        LiberarRecursosImagen();

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            MostrarEstadoInformativo(
                "🔒",
                "Sesión no disponible",
                "Inicia sesión nuevamente para visualizar tus comprobantes.");
            return;
        }

        _generacionSesionActual = generacion;
        _uidSesionActual = uid;

        string? gastoId = GastoId;
        string? comprobanteId = ComprobanteId;
        if (string.IsNullOrWhiteSpace(gastoId))
        {
            var url = Shell.Current?.CurrentState?.Location?.ToString() ?? string.Empty;
            gastoId = ExtraerParametroDeUrl(url, "gastoId");
            if (string.IsNullOrWhiteSpace(comprobanteId))
            {
                comprobanteId = ExtraerParametroDeUrl(url, "comprobanteId");
            }
        }

        if (string.IsNullOrWhiteSpace(gastoId))
        {
            MostrarEstadoInformativo(
                "📄",
                "Comprobante no disponible",
                "No se especificó un gasto válido para mostrar el comprobante.");
            return;
        }

        var cts = new CancellationTokenSource();
        var anterior = Interlocked.Exchange(ref _ctsCarga, cts);
        if (anterior is not null)
        {
            try { anterior.Cancel(); } catch { }
            try { anterior.Dispose(); } catch { }
        }

        long solicitudId = Volatile.Read(ref _solicitudCargaId);
        await CargarComprobanteSeguroAsync(gastoId.Trim(), comprobanteId?.Trim(), generacion, uid!, solicitudId, cts.Token);
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        CancelarCargaActiva();
        LiberarRecursosImagen();
    }

    private static string? ExtraerParametroDeUrl(string url, string nombreParametro)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(nombreParametro))
            return null;

        var match = System.Text.RegularExpressions.Regex.Match(
            url,
            $@"[?&]{System.Text.RegularExpressions.Regex.Escape(nombreParametro)}=([^&?]+)");
        return match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : null;
    }

    private async Task CargarComprobanteSeguroAsync(
        string gastoId,
        string? comprobanteIdEsperado,
        long generacion,
        string uid,
        long solicitudId,
        CancellationToken ct)
    {
        PanelEstado.IsVisible = false;
        PanelCargando.IsVisible = true;
        LblSubtituloComprobante.Text = "INTAI S.A.C. · Visor de comprobante";

        try
        {
            var gasto = await _gastoServicio.ObtenerGastoPorIdAsync(gastoId);
            if (!EsCargaVigente(generacion, uid, solicitudId, ct))
                return;

            var acceso = VisorComprobanteSeguridad.EvaluarAccesoComprobante(
                gasto,
                uid,
                comprobanteIdEsperado,
                _almacenamientoComprobantes);

            if (acceso.Estado != EstadoAccesoComprobante.Autorizado || string.IsNullOrWhiteSpace(acceso.RutaCanonizada))
            {
                string icono = acceso.Estado switch
                {
                    EstadoAccesoComprobante.SinImagen => "🖼",
                    EstadoAccesoComprobante.ArchivoInexistente => "📂",
                    EstadoAccesoComprobante.ArchivoDanado => "⚠",
                    _ => "🔒"
                };

                MostrarEstadoInformativo(
                    icono,
                    acceso.TituloEstado ?? "Comprobante no disponible",
                    acceso.MensajeEstado ?? "No se pudo visualizar el comprobante solicitado.");
                return;
            }

            string subtituloSeguro = ConstruirSubtituloSeguro(gasto!);
            string rutaAutorizada = acceso.RutaCanonizada;

            var decodificada = await VisorComprobanteSeguridad.CargarYDecodificarImagenSeguraAsync(
                rutaAutorizada,
                VisorComprobanteSeguridad.BordeMaximoDecodificacionVisorPx,
                ct);

            if (!EsCargaVigente(generacion, uid, solicitudId, ct))
                return;

            if (decodificada is null || decodificada.Bytes.Length == 0)
            {
                MostrarEstadoInformativo(
                    "⚠",
                    "No se pudo abrir la imagen",
                    "El archivo del comprobante está dañado o no puede decodificarse. Los datos del gasto se conservan intactos.");
                return;
            }

            _bytesImagenActual = decodificada.Bytes;
            _imagenAnchoNatural = decodificada.Ancho;
            _imagenAltoNatural = decodificada.Alto;
            _imagenCargada = true;

            LblSubtituloComprobante.Text = subtituloSeguro;
            var copiaReferencia = _bytesImagenActual;
            ImgComprobante.Source = ImageSource.FromStream(() => new MemoryStream(copiaReferencia, writable: false));
            ImgComprobante.IsVisible = true;

            PanelCargando.IsVisible = false;
            PanelEstado.IsVisible = false;
            BadgePorcentajeZoom.IsVisible = true;
            BarraControlesZoom.IsVisible = true;

            AplicarTransformacion(VisorComprobanteSeguridad.ZoomMinimo, 0, 0);
        }
        catch (OperationCanceledException)
        {
            // Cancelación controlada al salir de pantalla o cambiar sesión.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[H013-VISOR] Error controlado cargando comprobante ({ex.GetType().Name}).");
            if (EsCargaVigente(generacion, uid, solicitudId, ct))
            {
                MostrarEstadoInformativo(
                    "⚠",
                    "No se pudo abrir la imagen",
                    "Ocurrió un problema al abrir el comprobante. Los datos del gasto se conservan intactos.");
            }
        }
        finally
        {
            if (solicitudId == Volatile.Read(ref _solicitudCargaId))
            {
                PanelCargando.IsVisible = false;
            }
        }
    }

    private static string ConstruirSubtituloSeguro(Gasto gasto)
    {
        var tipo = gasto.Comprobante?.TipoComprobante?.Trim();
        var serie = gasto.Comprobante?.SerieNumero?.Trim();

        if (!string.IsNullOrWhiteSpace(tipo) && !string.IsNullOrWhiteSpace(serie))
            return $"{tipo} · {serie}";

        if (!string.IsNullOrWhiteSpace(tipo))
            return tipo;

        return "INTAI S.A.C. · Comprobante registrado";
    }

    private void MostrarEstadoInformativo(string icono, string titulo, string mensaje)
    {
        PanelCargando.IsVisible = false;
        ImgComprobante.IsVisible = false;
        BadgePorcentajeZoom.IsVisible = false;
        BarraControlesZoom.IsVisible = false;

        LblIconoEstado.Text = icono;
        LblEstadoTitulo.Text = titulo;
        LblEstadoMensaje.Text = mensaje;
        PanelEstado.IsVisible = true;
    }

    private void AplicarTransformacion(double nuevoZoom, double nuevoTx, double nuevoTy)
    {
        if (!_imagenCargada)
            return;

        double zoomSeguro = VisorComprobanteSeguridad.AcotarZoom(nuevoZoom);
        var (txClamped, tyClamped) = VisorComprobanteSeguridad.AcotarDesplazamiento(
            nuevoTx,
            nuevoTy,
            ViewportComprobante.Width,
            ViewportComprobante.Height,
            _imagenAnchoNatural,
            _imagenAltoNatural,
            zoomSeguro);

        _zoomActual = zoomSeguro;
        _txActual = txClamped;
        _tyActual = tyClamped;

        ImgComprobante.Scale = _zoomActual;
        ImgComprobante.TranslationX = _txActual;
        ImgComprobante.TranslationY = _tyActual;

        string porcentaje = $"{Math.Round(_zoomActual * 100):0}%";
        LblPorcentajeZoom.Text = porcentaje;
        LblZoomBarra.Text = porcentaje;

        bool puedeReducir = _zoomActual > VisorComprobanteSeguridad.ZoomMinimo + 0.001;
        bool puedeAumentar = _zoomActual < VisorComprobanteSeguridad.ZoomMaximo - 0.001;

        BtnZoomOut.IsEnabled = puedeReducir;
        BtnZoomOut.Opacity = puedeReducir ? 1.0 : 0.45;

        BtnZoomIn.IsEnabled = puedeAumentar;
        BtnZoomIn.Opacity = puedeAumentar ? 1.0 : 0.45;
    }

    private void CambiarZoomConProporcion(double nuevoZoom)
    {
        if (!_imagenCargada)
            return;

        double zoomPrevio = Math.Max(VisorComprobanteSeguridad.ZoomMinimo, _zoomActual);
        double zoomDestino = VisorComprobanteSeguridad.AcotarZoom(nuevoZoom);
        double ratio = zoomDestino / zoomPrevio;

        AplicarTransformacion(zoomDestino, _txActual * ratio, _tyActual * ratio);
    }

    private void OnViewportSizeChanged(object? sender, EventArgs e)
    {
        if (_imagenCargada)
        {
            AplicarTransformacion(_zoomActual, _txActual, _tyActual);
        }
    }

    private void OnAumentarZoomClicked(object? sender, EventArgs e)
    {
        if (!_imagenCargada)
            return;

        CambiarZoomConProporcion(_zoomActual + VisorComprobanteSeguridad.PasoZoomBoton);
    }

    private void OnReducirZoomClicked(object? sender, EventArgs e)
    {
        if (!_imagenCargada)
            return;

        CambiarZoomConProporcion(_zoomActual - VisorComprobanteSeguridad.PasoZoomBoton);
    }

    private void OnRestablecerVistaClicked(object? sender, EventArgs e)
    {
        if (!_imagenCargada)
            return;

        AplicarTransformacion(VisorComprobanteSeguridad.ZoomMinimo, 0, 0);
    }

    private void OnDobleToqueViewport(object? sender, Microsoft.Maui.Controls.TappedEventArgs e)
    {
        if (!_imagenCargada || _pinchEnCurso)
            return;

        if (_zoomActual > VisorComprobanteSeguridad.ZoomMinimo + 0.05)
        {
            AplicarTransformacion(VisorComprobanteSeguridad.ZoomMinimo, 0, 0);
        }
        else
        {
            AplicarTransformacion(2.0, 0, 0);
        }
    }

#if !WINDOWS
    private void OnPinchUpdated(object? sender, PinchGestureUpdatedEventArgs e)
    {
        if (!_imagenCargada)
            return;

        switch (e.Status)
        {
            case GestureStatus.Started:
                _pinchEnCurso = true;
                _zoomInicioPinch = _zoomActual;
                break;

            case GestureStatus.Running:
                double zoomObjetivo = _zoomInicioPinch * e.Scale;
                CambiarZoomConProporcion(zoomObjetivo);
                break;

            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                _pinchEnCurso = false;
                AplicarTransformacion(_zoomActual, _txActual, _tyActual);
                break;
        }
    }

    private void OnPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        if (!_imagenCargada || _pinchEnCurso || _zoomActual <= VisorComprobanteSeguridad.ZoomMinimo + 0.001)
            return;

        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _txInicioPan = _txActual;
                _tyInicioPan = _tyActual;
                break;

            case GestureStatus.Running:
                AplicarTransformacion(_zoomActual, _txInicioPan + e.TotalX, _tyInicioPan + e.TotalY);
                break;

            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                AplicarTransformacion(_zoomActual, _txActual, _tyActual);
                break;
        }
    }
#endif

#if WINDOWS
    private void OnViewportHandlerChanged(object? sender, EventArgs e)
    {
        ConectarEventosNativosWindows();
    }

    private void OnViewportHandlerChanging(object? sender, HandlerChangingEventArgs e)
    {
        DesconectarEventosNativosWindows();
    }

    private void ConectarEventosNativosWindows()
    {
        var platformView = ViewportComprobante.Handler?.PlatformView as UIElement;
        if (ReferenceEquals(_winViewportElement, platformView))
            return;

        DesconectarEventosNativosWindows();
        if (platformView is null)
            return;

        _winViewportElement = platformView;
        _winViewportElement.PointerWheelChanged += OnWinPointerWheelChanged;
        _winViewportElement.PointerPressed += OnWinPointerPressed;
        _winViewportElement.PointerMoved += OnWinPointerMoved;
        _winViewportElement.PointerReleased += OnWinPointerReleased;
        _winViewportElement.PointerCanceled += OnWinPointerReleased;
        _winViewportElement.PointerCaptureLost += OnWinPointerCaptureLost;
    }

    private void DesconectarEventosNativosWindows()
    {
        _winArrastrando = false;
        if (_winViewportElement is null)
            return;

        _winViewportElement.PointerWheelChanged -= OnWinPointerWheelChanged;
        _winViewportElement.PointerPressed -= OnWinPointerPressed;
        _winViewportElement.PointerMoved -= OnWinPointerMoved;
        _winViewportElement.PointerReleased -= OnWinPointerReleased;
        _winViewportElement.PointerCanceled -= OnWinPointerReleased;
        _winViewportElement.PointerCaptureLost -= OnWinPointerCaptureLost;
        _winViewportElement = null;
    }

    private void OnWinPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_imagenCargada || _winViewportElement is null)
            return;

        var punto = e.GetCurrentPoint(_winViewportElement);
        int delta = punto.Properties.MouseWheelDelta;
        if (delta == 0)
            return;

        double incremento = delta > 0
            ? VisorComprobanteSeguridad.PasoZoomRueda
            : -VisorComprobanteSeguridad.PasoZoomRueda;

        CambiarZoomConProporcion(_zoomActual + incremento);
        e.Handled = true;
    }

    private void OnWinPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_imagenCargada || _winViewportElement is null || _zoomActual <= VisorComprobanteSeguridad.ZoomMinimo + 0.001)
            return;

        var punto = e.GetCurrentPoint(_winViewportElement);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !punto.Properties.IsLeftButtonPressed)
            return;

        _winArrastrando = true;
        _winPointerId = e.Pointer.PointerId;
        _winInicioX = punto.Position.X;
        _winInicioY = punto.Position.Y;
        _winTxInicio = _txActual;
        _winTyInicio = _tyActual;

        _winViewportElement.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnWinPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_winArrastrando || !_imagenCargada || _winViewportElement is null || e.Pointer.PointerId != _winPointerId)
            return;

        var punto = e.GetCurrentPoint(_winViewportElement);
        double dx = punto.Position.X - _winInicioX;
        double dy = punto.Position.Y - _winInicioY;

        AplicarTransformacion(_zoomActual, _winTxInicio + dx, _winTyInicio + dy);
        e.Handled = true;
    }

    private void OnWinPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_winArrastrando || e.Pointer.PointerId != _winPointerId)
            return;

        _winArrastrando = false;
        try
        {
            _winViewportElement?.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
            // Ignorar si el puntero ya perdió captura.
        }
        e.Handled = true;
    }

    private void OnWinPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _winArrastrando = false;
    }
#endif

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        if (_navegando || Shell.Current is null)
            return;

        _navegando = true;
        CancelarCargaActiva();
        try
        {
            await Shell.Current.GoToAsync("..", animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[H013-VISOR] Error al regresar ({ex.GetType().Name}).");
        }
        finally
        {
            _navegando = false;
        }
    }
}
