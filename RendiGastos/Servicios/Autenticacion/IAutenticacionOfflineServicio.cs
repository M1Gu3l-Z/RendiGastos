namespace RendiGastos.Servicios.Autenticacion;

public interface IAutenticacionOfflineServicio
{
    Task<ResultadoHabilitacionOffline> CrearOActualizarAutorizacionAsync(
        string uid,
        string correo,
        string contrasena,
        DateTime? fechaServidorUtc = null,
        CancellationToken cancellationToken = default);

    Task<ResultadoVerificacionOffline> VerificarAccesoOfflineAsync(
        string correo,
        string contrasena,
        CancellationToken cancellationToken = default);

    Task<ResultadoRevocacionOffline> RevocarAutorizacionAsync();

    Task<ResultadoRevocacionOffline> RevocarAutorizacionSiCorreoCoincideAsync(string correo);

    Task<bool> TieneAutorizacionLocalActivaAsync();

    EstadoRelojSesionOffline EvaluarVigenciaYRelojEnMemoria(
        DateTime ultimaValidacionOnlineUtc,
        DateTime ultimaObservacionUtc,
        long ultimaObservacionElapsedMs);
}
