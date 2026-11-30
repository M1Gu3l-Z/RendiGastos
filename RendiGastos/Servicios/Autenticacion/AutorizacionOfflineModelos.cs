using System.Text.Json.Serialization;

namespace RendiGastos.Servicios.Autenticacion;

public enum EstadoSesionLocal
{
    SinSesion = 0,
    Autenticando = 1,
    SesionOfflineLocalValida = 2,
    SesionOnlineValida = 3,
    SesionExpirada = 4,
    SesionInvalidada = 5,
    RevocacionPendienteLimpieza = 6
}

public enum MotivoCierreSesion
{
    CierreExplicitoUsuario = 0,
    InvalidacionSeguridad = 1,
    RecreacionActividadOFalloNavegacion = 2
}

public enum MotivoRechazoOffline
{
    Ninguno = 0,
    NoHabilitadoEnDispositivo,
    AutorizacionRevocada,
    CredencialesInvalidas,
    AutorizacionExpirada,
    BloqueoTemporal,
    BloqueoDefinitivoRevocado,
    AnomaliaReloj,
    AlmacenamientoCorruptoOInaccesible,
    ErrorPersistenciaBloqueo,
    ParametrosInvalidos
}

public sealed record ResultadoHabilitacionOffline(
    bool Habilitado,
    bool RevocacionAnteriorConfirmada,
    string? MotivoFallo = null);

public sealed record ResultadoVerificacionOffline(
    bool Autorizado,
    MotivoRechazoOffline MotivoRechazo,
    string? Uid,
    string? CorreoNormalizado,
    DateTime LastOnlineValidationUtc,
    TimeSpan? EsperaRestanteBloqueo,
    bool RequiereRevocacionSeguridad,
    bool RevocacionConfirmada);

public sealed record ResultadoRevocacionOffline(
    bool Exito,
    bool RequiereLimpiezaPendiente);

public sealed record EstadoRelojSesionOffline(
    bool EsValido,
    bool Expirado,
    bool AnomaliaReloj);

public enum EstadoRevalidacionRemota
{
    SinSesionActiva = 0,
    YaOnlineValida,
    RevalidadaOnline,
    RequiereReautenticacionInteractiva,
    ErrorTransitorioRed,
    RevocadaPorServidor,
    DescartadaPorCambioSesion
}

public sealed record ResultadoRevalidacionRemota(
    EstadoRevalidacionRemota Estado,
    string? Mensaje = null);

internal sealed class RegistroAutorizacionOfflineDto
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("algorithm")]
    public string Algorithm { get; set; } = string.Empty;

    [JsonPropertyName("iterations")]
    public int Iterations { get; set; }

    [JsonPropertyName("recordId")]
    public string RecordId { get; set; } = string.Empty;

    [JsonPropertyName("keyEpoch")]
    public long KeyEpoch { get; set; }

    [JsonPropertyName("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonPropertyName("emailNormalized")]
    public string EmailNormalized { get; set; } = string.Empty;

    [JsonPropertyName("saltBase64")]
    public string SaltBase64 { get; set; } = string.Empty;

    [JsonPropertyName("verifierBase64")]
    public string VerifierBase64 { get; set; } = string.Empty;

    [JsonPropertyName("lastOnlineValidationUtcTicks")]
    public long LastOnlineValidationUtcTicks { get; set; }

    [JsonPropertyName("serverClockReferenceUtcTicks")]
    public long ServerClockReferenceUtcTicks { get; set; }

    [JsonPropertyName("lastObservedUtcTicks")]
    public long LastObservedUtcTicks { get; set; }

    [JsonPropertyName("lastObservedElapsedMs")]
    public long LastObservedElapsedMs { get; set; }

    [JsonPropertyName("revoked")]
    public bool Revoked { get; set; }

    [JsonPropertyName("integrityMacBase64")]
    public string IntegrityMacBase64 { get; set; } = string.Empty;
}

internal sealed class EstadoIntentosOfflineDto
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("recordId")]
    public string RecordId { get; set; } = string.Empty;

    [JsonPropertyName("keyEpoch")]
    public long KeyEpoch { get; set; }

    [JsonPropertyName("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonPropertyName("failedAttempts")]
    public int FailedAttempts { get; set; }

    [JsonPropertyName("lockoutUntilUtcTicks")]
    public long LockoutUntilUtcTicks { get; set; }

    [JsonPropertyName("lastAttemptUtcTicks")]
    public long LastAttemptUtcTicks { get; set; }

    [JsonPropertyName("lastAttemptElapsedMs")]
    public long LastAttemptElapsedMs { get; set; }

    [JsonPropertyName("lockedOutPermanently")]
    public bool LockedOutPermanently { get; set; }

    [JsonPropertyName("integrityMacBase64")]
    public string IntegrityMacBase64 { get; set; } = string.Empty;
}
