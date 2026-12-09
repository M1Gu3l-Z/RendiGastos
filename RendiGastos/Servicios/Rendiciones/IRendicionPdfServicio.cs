namespace RendiGastos.Servicios.Rendiciones;

public enum EstadoAnexoPdf
{
    Incluido,
    SinImagen,
    ArchivoNoDisponible,
    ArchivoDanado,
    AccesoNoAutorizado
}

public enum TipoDocumentoPdf
{
    Preliminar,
    DefinitivoAprobado
}

public sealed record OpcionesGeneracionPdf(
    bool IncluirDetalleProductos = false);

public sealed record ResultadoGeneracionPdf(
    bool Exito,
    string? RutaArchivoPdf,
    string? NombreArchivoSugerido,
    long TamanoBytes,
    int CantidadPaginas,
    bool TieneDocumentacionIncompleta,
    int AnexosIncluidos,
    int AnexosSinImagen,
    int AnexosIncompletos,
    string? MensajeError,
    bool Cancelado = false,
    bool IncluyeDetalleProductos = false,
    TipoDocumentoPdf TipoDocumento = TipoDocumentoPdf.Preliminar);

public sealed record ResultadoAccionPdf(
    bool Exito,
    bool Cancelado,
    string? RutaDestino,
    string? Mensaje);

public interface IRendicionPdfServicio
{
    Task<ResultadoGeneracionPdf> GenerarPdfRendicionAsync(
        string rendicionId,
        long? generacionSesionEsperada = null,
        string? uidEsperado = null,
        CancellationToken cancellationToken = default,
        OpcionesGeneracionPdf? opciones = null);

    Task<ResultadoAccionPdf> AbrirPdfAsync(
        string rutaPdf,
        string? titulo = null);

    Task<ResultadoAccionPdf> GuardarPdfAsync(
        string rutaPdf,
        string nombreSugerido,
        CancellationToken cancellationToken = default);

    Task<ResultadoAccionPdf> CompartirPdfAsync(
        string rutaPdf,
        string? titulo = null);
}
