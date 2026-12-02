using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RendiGastos.Servicios.Autenticacion;

internal static class AlmacenSeguroSincronizacion
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal static void TrazarAuthSegura(string mensaje)
    {
        Debug.WriteLine(mensaje);
#if ANDROID && DEBUG
        try
        {
            Android.Util.Log.Info("RG_AUTH", mensaje);
        }
        catch
        {
            // Ignorar si Android.Util.Log no está disponible
        }
#endif
    }

#if ANDROID
    private static readonly string AndroidAlias =
        $"{Android.App.Application.Context.PackageName}.microsoft.maui.essentials.preferences";
    private static readonly string AndroidOfflineAlias =
        $"{Android.App.Application.Context.PackageName}.rendigastos.offline_auth.v1";
    private static Android.Content.ISharedPreferences? _cachedAndroidPrefs;
    private static Android.Content.ISharedPreferences? _cachedAndroidOfflinePrefs;
    private static int _precalentamientoAndroidIniciado;

    private static bool EsClaveOffline(string key) =>
        string.Equals(key, AutenticacionOfflineServicio.KeyDeviceKey, StringComparison.Ordinal) ||
        string.Equals(key, AutenticacionOfflineServicio.KeyRecord, StringComparison.Ordinal) ||
        string.Equals(key, AutenticacionOfflineServicio.KeyLockout, StringComparison.Ordinal);

    private static bool EsExcepcionCorrupcionKeyStore(Exception ex)
    {
        return ex is Android.Security.KeyStoreException
            or Java.Security.KeyStoreException
            or Javax.Crypto.BadPaddingException
            or Java.Security.GeneralSecurityException
            || string.Equals(ex.GetType().Name, "InvalidProtocolBufferException", StringComparison.Ordinal);
    }

    private static void LimpiarArchivoPreferenciasCorruptoAndroid(string alias)
    {
        try
        {
            using var rawPrefs = Android.App.Application.Context.GetSharedPreferences(
                alias,
                Android.Content.FileCreationMode.Private);
            using var editor = rawPrefs?.Edit();
            editor?.Clear()?.Commit();
        }
        catch (Exception ex)
        {
            TrazarAuthSegura($"[AUTH-STORAGE] Aviso limpiando preferencias corruptas ({ex.GetType().Name}).");
        }
    }

    private static Android.Content.ISharedPreferences CrearEncryptedSharedPreferencesAndroid(string alias)
    {
        var context = Android.App.Application.Context;
#pragma warning disable CS0618 // Compatibilidad exacta con Microsoft.Maui.Storage.SecureStorageImplementation en .NET MAUI 10
        var keyScheme = AndroidX.Security.Crypto.MasterKey.KeyScheme.Aes256Gcm
            ?? throw new InvalidOperationException("No se pudo resolver KeyScheme AES256_GCM.");
        var masterKeyBuilder = new AndroidX.Security.Crypto.MasterKey.Builder(context, alias);
        masterKeyBuilder.SetKeyScheme(keyScheme);
        var masterKey = masterKeyBuilder.Build()
            ?? throw new InvalidOperationException("No se pudo construir MasterKey de Android KeyStore.");

        var keyEncryptionScheme = AndroidX.Security.Crypto.EncryptedSharedPreferences.PrefKeyEncryptionScheme.Aes256Siv
            ?? throw new InvalidOperationException("No se pudo resolver PrefKeyEncryptionScheme AES256_SIV.");
        var valueEncryptionScheme = AndroidX.Security.Crypto.EncryptedSharedPreferences.PrefValueEncryptionScheme.Aes256Gcm
            ?? throw new InvalidOperationException("No se pudo resolver PrefValueEncryptionScheme AES256_GCM.");

        return AndroidX.Security.Crypto.EncryptedSharedPreferences.Create(
                   context,
                   alias,
                   masterKey,
                   keyEncryptionScheme,
                   valueEncryptionScheme)
               ?? throw new InvalidOperationException("No se pudo abrir EncryptedSharedPreferences.");
#pragma warning restore CS0618
    }

    private static Android.Content.ISharedPreferences ObtenerEncryptedPrefsBloqueado(bool esBovedaOffline, bool permitirLimpiarSiCorrupto)
    {
        ref var cache = ref (esBovedaOffline ? ref _cachedAndroidOfflinePrefs : ref _cachedAndroidPrefs);
        string alias = esBovedaOffline ? AndroidOfflineAlias : AndroidAlias;

        if (cache is not null)
            return cache;

        try
        {
            cache = CrearEncryptedSharedPreferencesAndroid(alias);
            return cache;
        }
        catch (Exception ex1) when (EsExcepcionCorrupcionKeyStore(ex1))
        {
            TrazarAuthSegura($"[AUTH-STORAGE] Primer intento fallido abriendo boveda={(esBovedaOffline ? "offline" : "shared")} ex={ex1.GetType().Name}; reintentando sin borrar.");
            InvalidarCacheAndroidBloqueado(esBovedaOffline);
            try
            {
                cache = CrearEncryptedSharedPreferencesAndroid(alias);
                return cache;
            }
            catch (Exception ex2) when (EsExcepcionCorrupcionKeyStore(ex2))
            {
                if (!permitirLimpiarSiCorrupto)
                {
                    TrazarAuthSegura($"[AUTH-STORAGE] Reintento fallido en lectura boveda={(esBovedaOffline ? "offline" : "shared")} ex={ex2.GetType().Name}; conservando archivo sin borrar.");
                    throw;
                }

                TrazarAuthSegura($"[AUTH-STORAGE] Corrupcion confirmada al escribir en boveda={(esBovedaOffline ? "offline" : "shared")} ex={ex2.GetType().Name}; reiniciando boveda.");
                LimpiarArchivoPreferenciasCorruptoAndroid(alias);
                cache = CrearEncryptedSharedPreferencesAndroid(alias);
                return cache;
            }
        }
    }

    private static void InvalidarCacheAndroidBloqueado(bool esBovedaOffline)
    {
        ref var cache = ref (esBovedaOffline ? ref _cachedAndroidOfflinePrefs : ref _cachedAndroidPrefs);
        var prev = cache;
        cache = null;
        try
        {
            prev?.Dispose();
        }
        catch
        {
            // Ignorar errores al liberar referencia previa
        }
    }

    private static string? LeerClaveAndroidBloqueado(Android.Content.ISharedPreferences prefs, string key, bool esBovedaOffline)
    {
        try
        {
            return prefs.GetString(key, null);
        }
        catch (Exception ex) when (ex is Java.Security.GeneralSecurityException or Java.Lang.SecurityException)
        {
            TrazarAuthSegura($"[AUTH-STORAGE] Error descifrando clave en boveda={(esBovedaOffline ? "offline" : "shared")} ({ex.GetType().Name}).");
            InvalidarCacheAndroidBloqueado(esBovedaOffline);
            return null;
        }
    }

    private static string? LeerClaveConFallbackLegadoAndroidBloqueado(string key)
    {
        if (!EsClaveOffline(key))
        {
            var prefsShared = ObtenerEncryptedPrefsBloqueado(esBovedaOffline: false, permitirLimpiarSiCorrupto: false);
            return LeerClaveAndroidBloqueado(prefsShared, key, esBovedaOffline: false);
        }

        var prefsOffline = ObtenerEncryptedPrefsBloqueado(esBovedaOffline: true, permitirLimpiarSiCorrupto: false);
        var valor = LeerClaveAndroidBloqueado(prefsOffline, key, esBovedaOffline: true);
        if (valor is not null)
            return valor;

        // Compatibilidad de lectura única con instalaciones previas que aún tengan las claves en el alias compartido.
        try
        {
            var prefsLegado = ObtenerEncryptedPrefsBloqueado(esBovedaOffline: false, permitirLimpiarSiCorrupto: false);
            return LeerClaveAndroidBloqueado(prefsLegado, key, esBovedaOffline: false);
        }
        catch
        {
            return null;
        }
    }

    private static void AplicarLoteEnBovedaAndroidBloqueado(
        bool esBovedaOffline,
        IReadOnlyList<string>? keysToRemove,
        IReadOnlyList<KeyValuePair<string, string>>? entriesToSet)
    {
        bool hayRemociones = keysToRemove is { Count: > 0 };
        bool hayEscrituras = entriesToSet is { Count: > 0 };
        if (!hayRemociones && !hayEscrituras)
            return;

        try
        {
            var prefs = ObtenerEncryptedPrefsBloqueado(esBovedaOffline, permitirLimpiarSiCorrupto: hayEscrituras);
            using var editor = prefs.Edit()
                ?? throw new InvalidOperationException("No se pudo abrir el editor de almacenamiento seguro.");

            if (keysToRemove is not null)
            {
                for (int i = 0; i < keysToRemove.Count; i++)
                {
                    editor.Remove(keysToRemove[i]);
                }
            }

            if (entriesToSet is not null)
            {
                for (int i = 0; i < entriesToSet.Count; i++)
                {
                    var kv = entriesToSet[i];
                    if (kv.Value is null)
                        editor.Remove(kv.Key);
                    else
                        editor.PutString(kv.Key, kv.Value);
                }
            }

            if (!editor.Commit())
            {
                InvalidarCacheAndroidBloqueado(esBovedaOffline);
                throw new IOException("No se pudo confirmar la transacción en EncryptedSharedPreferences.");
            }
        }
        catch
        {
            InvalidarCacheAndroidBloqueado(esBovedaOffline);
            throw;
        }
    }

    private static void AplicarLoteAndroidBloqueado(
        IReadOnlyList<string>? keysToRemove,
        IReadOnlyList<KeyValuePair<string, string>>? entriesToSet)
    {
        List<string>? remOffline = null;
        List<string>? remShared = null;
        if (keysToRemove is not null)
        {
            for (int i = 0; i < keysToRemove.Count; i++)
            {
                var k = keysToRemove[i];
                if (EsClaveOffline(k))
                {
                    (remOffline ??= new List<string>()).Add(k);
                    // Al revocar/eliminar claves offline, limpiar también cualquier copia legada en el alias compartido.
                    (remShared ??= new List<string>()).Add(k);
                }
                else
                {
                    (remShared ??= new List<string>()).Add(k);
                }
            }
        }

        List<KeyValuePair<string, string>>? setOffline = null;
        List<KeyValuePair<string, string>>? setShared = null;
        if (entriesToSet is not null)
        {
            for (int i = 0; i < entriesToSet.Count; i++)
            {
                var kv = entriesToSet[i];
                if (EsClaveOffline(kv.Key))
                    (setOffline ??= new List<KeyValuePair<string, string>>()).Add(kv);
                else
                    (setShared ??= new List<KeyValuePair<string, string>>()).Add(kv);
            }
        }

        if (remOffline is not null || setOffline is not null)
        {
            AplicarLoteEnBovedaAndroidBloqueado(esBovedaOffline: true, remOffline, setOffline);
        }

        if (remShared is not null || setShared is not null)
        {
            // Si solo se limpian claves offline legadas en la bóveda compartida y esa bóveda falla, no bloquear la operación principal.
            bool soloLimpiezaLegadaOffline = setShared is null &&
                                             remShared is not null &&
                                             remShared.TrueForAll(EsClaveOffline);
            if (soloLimpiezaLegadaOffline)
            {
                try
                {
                    AplicarLoteEnBovedaAndroidBloqueado(esBovedaOffline: false, remShared, null);
                }
                catch (Exception ex)
                {
                    TrazarAuthSegura($"[AUTH-STORAGE] Aviso limpiando copias legadas offline ({ex.GetType().Name}).");
                }
            }
            else
            {
                AplicarLoteEnBovedaAndroidBloqueado(esBovedaOffline: false, remShared, setShared);
            }
        }
    }
#endif

    public static void PrecalentarEnSegundoPlano()
    {
#if ANDROID
        if (Interlocked.CompareExchange(ref _precalentamientoAndroidIniciado, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var sw = Stopwatch.StartNew();
                _ = ObtenerEncryptedPrefsBloqueado(esBovedaOffline: true, permitirLimpiarSiCorrupto: false);
                _ = ObtenerEncryptedPrefsBloqueado(esBovedaOffline: false, permitirLimpiarSiCorrupto: false);
                TrazarAuthSegura($"[AUTH-STORAGE] Precalentamiento Android bovedas completado en {sw.ElapsedMilliseconds}ms.");
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _precalentamientoAndroidIniciado, 0);
                TrazarAuthSegura($"[AUTH-STORAGE] Aviso precalentando almacenamiento seguro ({ex.GetType().Name}).");
            }
            finally
            {
                Gate.Release();
            }
        });
#endif
    }

    public static async Task<string?> GetAsync(string key)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
#if ANDROID
            return await Task.Run(() => LeerClaveConFallbackLegadoAndroidBloqueado(key)).ConfigureAwait(false);
#else
            return await SecureStorage.GetAsync(key).ConfigureAwait(false);
#endif
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<Dictionary<string, string?>> GetManyAsync(IReadOnlyList<string> keys)
    {
        var resultado = new Dictionary<string, string?>(keys.Count, StringComparer.Ordinal);
        if (keys.Count == 0)
            return resultado;

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
#if ANDROID
            return await Task.Run(() =>
            {
                var dict = new Dictionary<string, string?>(keys.Count, StringComparer.Ordinal);
                bool todasOffline = true;
                for (int i = 0; i < keys.Count; i++)
                {
                    if (!EsClaveOffline(keys[i]))
                    {
                        todasOffline = false;
                        break;
                    }
                }

                if (todasOffline)
                {
                    var prefsOffline = ObtenerEncryptedPrefsBloqueado(esBovedaOffline: true, permitirLimpiarSiCorrupto: false);
                    bool algunaEnDedicada = false;
                    for (int i = 0; i < keys.Count; i++)
                    {
                        var key = keys[i];
                        var v = LeerClaveAndroidBloqueado(prefsOffline, key, esBovedaOffline: true);
                        dict[key] = v;
                        if (v is not null) algunaEnDedicada = true;
                    }

                    if (!algunaEnDedicada)
                    {
                        try
                        {
                            var prefsLegado = ObtenerEncryptedPrefsBloqueado(esBovedaOffline: false, permitirLimpiarSiCorrupto: false);
                            bool algunaEnLegado = false;
                            for (int i = 0; i < keys.Count; i++)
                            {
                                var key = keys[i];
                                var v = LeerClaveAndroidBloqueado(prefsLegado, key, esBovedaOffline: false);
                                dict[key] = v;
                                if (v is not null) algunaEnLegado = true;
                            }
                            if (algunaEnLegado)
                            {
                                TrazarAuthSegura("[AUTH-STORAGE] Lectura offline satisfecha desde boveda legada.");
                            }
                        }
                        catch (Exception ex)
                        {
                            TrazarAuthSegura($"[AUTH-STORAGE] Aviso leyendo boveda legada ({ex.GetType().Name}).");
                        }
                    }

                    return dict;
                }

                for (int i = 0; i < keys.Count; i++)
                {
                    var key = keys[i];
                    dict[key] = LeerClaveConFallbackLegadoAndroidBloqueado(key);
                }
                return dict;
            }).ConfigureAwait(false);
#else
            for (int i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                resultado[key] = await SecureStorage.GetAsync(key).ConfigureAwait(false);
            }
            return resultado;
#endif
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task SetAsync(string key, string value)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
#if ANDROID
            await Task.Run(() =>
            {
                AplicarLoteAndroidBloqueado(
                    keysToRemove: null,
                    entriesToSet: new[] { new KeyValuePair<string, string>(key, value) });
            }).ConfigureAwait(false);
#else
            await SecureStorage.SetAsync(key, value).ConfigureAwait(false);
#endif
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task SetManyAsync(IReadOnlyList<KeyValuePair<string, string>> entries)
    {
        if (entries.Count == 0)
            return;

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
#if ANDROID
            await Task.Run(() =>
            {
                AplicarLoteAndroidBloqueado(keysToRemove: null, entriesToSet: entries);
            }).ConfigureAwait(false);
#else
            for (int i = 0; i < entries.Count; i++)
            {
                await SecureStorage.SetAsync(entries[i].Key, entries[i].Value).ConfigureAwait(false);
            }
#endif
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task ApplyBatchAsync(
        IReadOnlyList<string>? keysToRemove,
        IReadOnlyList<KeyValuePair<string, string>>? entriesToSet)
    {
        bool hayRemociones = keysToRemove is { Count: > 0 };
        bool hayEscrituras = entriesToSet is { Count: > 0 };
        if (!hayRemociones && !hayEscrituras)
            return;

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
#if ANDROID
            await Task.Run(() =>
            {
                AplicarLoteAndroidBloqueado(keysToRemove, entriesToSet);
            }).ConfigureAwait(false);
#else
            if (keysToRemove is not null)
            {
                for (int i = 0; i < keysToRemove.Count; i++)
                {
                    var clave = keysToRemove[i];
                    await Task.Run(() => SecureStorage.Remove(clave)).ConfigureAwait(false);
                }
            }

            if (entriesToSet is not null)
            {
                for (int i = 0; i < entriesToSet.Count; i++)
                {
                    await SecureStorage.SetAsync(entriesToSet[i].Key, entriesToSet[i].Value).ConfigureAwait(false);
                }
            }
#endif
        }
        finally
        {
            Gate.Release();
        }
    }

    public static bool RemoveSync(string key)
    {
        Gate.Wait();
        try
        {
#if ANDROID
            AplicarLoteAndroidBloqueado(keysToRemove: new[] { key }, entriesToSet: null);
            return true;
#else
            return SecureStorage.Remove(key);
#endif
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<bool> RemoveAsync(string key)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
#if ANDROID
            await Task.Run(() =>
            {
                AplicarLoteAndroidBloqueado(keysToRemove: new[] { key }, entriesToSet: null);
            }).ConfigureAwait(false);
            return true;
#else
            return await Task.Run(() => SecureStorage.Remove(key)).ConfigureAwait(false);
#endif
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task RemoveManyAsync(IReadOnlyList<string> keys)
    {
        if (keys.Count == 0)
            return;

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
#if ANDROID
            await Task.Run(() =>
            {
                AplicarLoteAndroidBloqueado(keysToRemove: keys, entriesToSet: null);
            }).ConfigureAwait(false);
#else
            Exception? primerError = null;
            for (int i = 0; i < keys.Count; i++)
            {
                var clave = keys[i];
                try
                {
                    await Task.Run(() => SecureStorage.Remove(clave)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    primerError ??= ex;
                }
            }

            if (primerError is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primerError).Throw();
            }
#endif
        }
        finally
        {
            Gate.Release();
        }
    }
}

internal interface IAlmacenSeguroOffline
{
    Task<string?> GetAsync(string key);
    Task SetAsync(string key, string value);
    bool Remove(string key);
}

internal interface IRelojMonotonicoOffline
{
    DateTime UtcNow { get; }
    long ElapsedMilliseconds { get; }
}

internal sealed class AlmacenSeguroMauiOffline : IAlmacenSeguroOffline
{
    public Task<string?> GetAsync(string key) => AlmacenSeguroSincronizacion.GetAsync(key);
    public Task<Dictionary<string, string?>> GetManyAsync(IReadOnlyList<string> keys) => AlmacenSeguroSincronizacion.GetManyAsync(keys);
    public Task SetAsync(string key, string value) => AlmacenSeguroSincronizacion.SetAsync(key, value);
    public Task SetManyAsync(IReadOnlyList<KeyValuePair<string, string>> entries) => AlmacenSeguroSincronizacion.SetManyAsync(entries);
    public Task ApplyBatchAsync(IReadOnlyList<string>? keysToRemove, IReadOnlyList<KeyValuePair<string, string>>? entriesToSet) =>
        AlmacenSeguroSincronizacion.ApplyBatchAsync(keysToRemove, entriesToSet);
    public bool Remove(string key) => AlmacenSeguroSincronizacion.RemoveSync(key);
    public Task<bool> RemoveAsync(string key) => AlmacenSeguroSincronizacion.RemoveAsync(key);
    public Task RemoveManyAsync(IReadOnlyList<string> keys) => AlmacenSeguroSincronizacion.RemoveManyAsync(keys);
}

internal sealed class RelojSistemaOffline : IRelojMonotonicoOffline
{
    public DateTime UtcNow => DateTime.UtcNow;
    public long ElapsedMilliseconds => Environment.TickCount64;
}

public sealed class AutenticacionOfflineServicio : IAutenticacionOfflineServicio
{
    public const string KeyDeviceKey = "auth_offline_device_key_v1";
    public const string KeyRecord = "auth_offline_record_v1";
    public const string KeyLockout = "auth_offline_lockout_v1";

    public const int SchemaVersionActual = 1;
    public const string AlgoritmoActual = "PBKDF2-HMAC-SHA256";
    public const int IteracionesMinimasAutorizadas = 600_000;
    public const int IteracionesMaximasAdmitidas = 2_000_000;
    public const int LongitudSaltBytes = 32;
    public const int LongitudClaveDerivadaBytes = 32;
    public const int LongitudClaveDispositivoBytes = 32;
    public const int MaxDiasOffline = 30;
    public const int MaxIntentosFallidos = 10;

    private static readonly TimeSpan ToleranciaDerivaReloj = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ToleranciaDesfaseServidor = TimeSpan.FromMinutes(15);

    private const string DominioVerificador = "RendiGastos:OfflineVerifier:v1";
    private const string DominioRegistro = "RendiGastos:OfflineRecord:v1";
    private const string DominioBloqueo = "RendiGastos:OfflineLockout:v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        WriteIndented = false
    };

    private readonly IAlmacenSeguroOffline _almacen;
    private readonly IRelojMonotonicoOffline _reloj;

    public AutenticacionOfflineServicio()
        : this(new AlmacenSeguroMauiOffline(), new RelojSistemaOffline())
    {
    }

    internal AutenticacionOfflineServicio(IAlmacenSeguroOffline almacen, IRelojMonotonicoOffline reloj)
    {
        _almacen = almacen ?? throw new ArgumentNullException(nameof(almacen));
        _reloj = reloj ?? throw new ArgumentNullException(nameof(reloj));
    }

    internal sealed class ClaveOfflinePrederivada : IDisposable
    {
        private int _disposed;

        public byte[] Salt { get; }
        public byte[] DerivedKey { get; }
        public int Iterations { get; }

        public ClaveOfflinePrederivada(byte[] salt, byte[] derivedKey, int iterations)
        {
            Salt = salt;
            DerivedKey = derivedKey;
            Iterations = iterations;
        }

        public bool EsValida =>
            Volatile.Read(ref _disposed) == 0 &&
            Salt.Length == LongitudSaltBytes &&
            DerivedKey.Length == LongitudClaveDerivadaBytes &&
            Iterations == IteracionesMinimasAutorizadas;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                CryptographicOperations.ZeroMemory(Salt);
                CryptographicOperations.ZeroMemory(DerivedKey);
            }
        }
    }

    internal static ClaveOfflinePrederivada PreDerivarClaveOffline(string contrasena)
    {
        var salt = new byte[LongitudSaltBytes];
        RandomNumberGenerator.Fill(salt);
        byte[] passwordBytes = Encoding.UTF8.GetBytes(contrasena);
        try
        {
            var dk = Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes,
                salt,
                IteracionesMinimasAutorizadas,
                HashAlgorithmName.SHA256,
                LongitudClaveDerivadaBytes);
            return new ClaveOfflinePrederivada(salt, dk, IteracionesMinimasAutorizadas);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(salt);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    public Task<ResultadoHabilitacionOffline> CrearOActualizarAutorizacionAsync(
        string uid,
        string correo,
        string contrasena,
        DateTime? fechaServidorUtc = null,
        CancellationToken cancellationToken = default)
    {
        return CrearOActualizarAutorizacionInternoAsync(
            uid,
            correo,
            contrasena,
            fechaServidorUtc,
            prederivada: null,
            cancellationToken);
    }

    internal Task<ResultadoHabilitacionOffline> CrearOActualizarAutorizacionConPrederivadaAsync(
        string uid,
        string correo,
        string contrasena,
        DateTime? fechaServidorUtc,
        ClaveOfflinePrederivada? prederivada,
        CancellationToken cancellationToken = default)
    {
        return CrearOActualizarAutorizacionInternoAsync(
            uid,
            correo,
            contrasena,
            fechaServidorUtc,
            prederivada,
            cancellationToken);
    }

    private async Task<ResultadoHabilitacionOffline> CrearOActualizarAutorizacionInternoAsync(
        string uid,
        string correo,
        string contrasena,
        DateTime? fechaServidorUtc,
        ClaveOfflinePrederivada? prederivada,
        CancellationToken cancellationToken)
    {
        if (!EsUidValido(uid) || string.IsNullOrWhiteSpace(correo) || string.IsNullOrEmpty(contrasena))
        {
            AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_CREATE_FAIL_PARAMS");
            var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
            return new ResultadoHabilitacionOffline(false, rev.Exito, "Parámetros de identidad inválidos.");
        }

        var emailNorm = NormalizarCorreo(correo);
        var nowUtc = _reloj.UtcNow;
        var nowElapsedMs = _reloj.ElapsedMilliseconds;

        if (!EsFechaPlausible(nowUtc))
        {
            AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_CREATE_FAIL_DEVICE_CLOCK");
            var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
            return new ResultadoHabilitacionOffline(false, rev.Exito, "El reloj del dispositivo no tiene una fecha válida.");
        }

        DateTime lastOnlineValidationUtc;
        long serverClockReferenceTicks = 0;

        if (fechaServidorUtc.HasValue && EsFechaPlausible(fechaServidorUtc.Value.ToUniversalTime()))
        {
            var serverUtc = fechaServidorUtc.Value.ToUniversalTime();
            var desfase = (nowUtc - serverUtc).Duration();
            if (desfase > ToleranciaDesfaseServidor)
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] OFF_AUTH_CREATE_FAIL_CLOCK_SKEW skewSec={(long)desfase.TotalSeconds}");
                var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
                return new ResultadoHabilitacionOffline(
                    false,
                    rev.Exito,
                    "La fecha u hora del dispositivo presenta un desfase excesivo respecto al servidor.");
            }

            lastOnlineValidationUtc = serverUtc;
            serverClockReferenceTicks = serverUtc.Ticks;
        }
        else
        {
            lastOnlineValidationUtc = nowUtc;
        }

        byte[]? nuevaClaveDispositivo = null;
        byte[]? salt = null;
        byte[]? verificador = null;

        try
        {
            long keyEpoch = await CalcularSiguienteEpochAsync(nowUtc).ConfigureAwait(false);
            string recordId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

            nuevaClaveDispositivo = new byte[LongitudClaveDispositivoBytes];
            RandomNumberGenerator.Fill(nuevaClaveDispositivo);

            if (prederivada is not null && prederivada.EsValida)
            {
                cancellationToken.ThrowIfCancellationRequested();
                salt = new byte[LongitudSaltBytes];
                Buffer.BlockCopy(prederivada.Salt, 0, salt, 0, LongitudSaltBytes);
                verificador = CalcularVerificadorDesdeClaveDerivada(
                    prederivada.DerivedKey,
                    nuevaClaveDispositivo,
                    uid,
                    emailNorm);
            }
            else
            {
                salt = new byte[LongitudSaltBytes];
                RandomNumberGenerator.Fill(salt);

                var claveDispositivoCopia = nuevaClaveDispositivo;
                var saltCopia = salt;
                verificador = await Task.Run(
                    () => DerivarVerificador(contrasena, saltCopia, IteracionesMinimasAutorizadas, claveDispositivoCopia, uid, emailNorm),
                    cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var registro = new RegistroAutorizacionOfflineDto
            {
                SchemaVersion = SchemaVersionActual,
                Algorithm = AlgoritmoActual,
                Iterations = IteracionesMinimasAutorizadas,
                RecordId = recordId,
                KeyEpoch = keyEpoch,
                Uid = uid,
                EmailNormalized = emailNorm,
                SaltBase64 = Convert.ToBase64String(salt),
                VerifierBase64 = Convert.ToBase64String(verificador),
                LastOnlineValidationUtcTicks = lastOnlineValidationUtc.Ticks,
                ServerClockReferenceUtcTicks = serverClockReferenceTicks,
                LastObservedUtcTicks = nowUtc.Ticks,
                LastObservedElapsedMs = nowElapsedMs,
                Revoked = false
            };
            registro.IntegrityMacBase64 = Convert.ToBase64String(CalcularMacRegistro(nuevaClaveDispositivo, registro));

            var bloqueoInicial = new EstadoIntentosOfflineDto
            {
                SchemaVersion = SchemaVersionActual,
                RecordId = recordId,
                KeyEpoch = keyEpoch,
                Uid = uid,
                FailedAttempts = 0,
                LockoutUntilUtcTicks = 0,
                LastAttemptUtcTicks = 0,
                LastAttemptElapsedMs = 0,
                LockedOutPermanently = false
            };
            bloqueoInicial.IntegrityMacBase64 = Convert.ToBase64String(CalcularMacBloqueo(nuevaClaveDispositivo, bloqueoInicial));

            string keyBase64 = Convert.ToBase64String(nuevaClaveDispositivo);
            string lockoutJson = JsonSerializer.Serialize(bloqueoInicial, JsonOptions);
            string recordJson = JsonSerializer.Serialize(registro, JsonOptions);

            // Protocolo resistente a fallos parciales (OBS-OFF-03):
            // 1. Limpiar registros previos y rotar K_device primero (invalida criptográficamente cualquier registro anterior).
            if (_almacen is AlmacenSeguroMauiOffline mauiAlmacen)
            {
                await mauiAlmacen.ApplyBatchAsync(
                    keysToRemove: new[] { KeyRecord, KeyLockout },
                    entriesToSet: new[] { new KeyValuePair<string, string>(KeyDeviceKey, keyBase64) }).ConfigureAwait(false);

                // 2. Escribir contador inicial y registro de autorización en una sola transacción atómica.
                await mauiAlmacen.SetManyAsync(new[]
                {
                    new KeyValuePair<string, string>(KeyLockout, lockoutJson),
                    new KeyValuePair<string, string>(KeyRecord, recordJson)
                }).ConfigureAwait(false);
            }
            else
            {
                await IntentarEliminarClaveAsync(KeyRecord).ConfigureAwait(false);
                await IntentarEliminarClaveAsync(KeyLockout).ConfigureAwait(false);
                await _almacen.SetAsync(KeyDeviceKey, keyBase64).ConfigureAwait(false);

                // 2. Escribir contador inicial ligado al mismo RecordId y KeyEpoch.
                await _almacen.SetAsync(KeyLockout, lockoutJson).ConfigureAwait(false);

                // 3. Escribir registro de autorización offline al final.
                await _almacen.SetAsync(KeyRecord, recordJson).ConfigureAwait(false);
            }

            // 4. Verificación obligatoria de lectura posterior sobre las tres claves.
            bool verificado = await VerificarPersistenciaCompletaAsync(
                nuevaClaveDispositivo,
                uid,
                emailNorm,
                recordId,
                keyEpoch).ConfigureAwait(false);

            if (!verificado)
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_CREATE_FAIL_VERIFY");
                var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
                return new ResultadoHabilitacionOffline(
                    false,
                    rev.Exito,
                    "No se pudo confirmar la integridad de la autorización sin conexión.");
            }

            return new ResultadoHabilitacionOffline(true, true, null);
        }
        catch (OperationCanceledException)
        {
            AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_CREATE_CANCELLED");
            var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
            return new ResultadoHabilitacionOffline(false, rev.Exito, "La habilitación del acceso sin conexión fue cancelada.");
        }
        catch (Exception ex)
        {
            AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] OFF_AUTH_CREATE_FAIL_STORAGE ex={ex.GetType().Name}");
            var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
            return new ResultadoHabilitacionOffline(
                false,
                rev.Exito,
                "No se pudo guardar la autorización sin conexión en el almacenamiento seguro.");
        }
        finally
        {
            if (nuevaClaveDispositivo is not null) CryptographicOperations.ZeroMemory(nuevaClaveDispositivo);
            if (salt is not null) CryptographicOperations.ZeroMemory(salt);
            if (verificador is not null) CryptographicOperations.ZeroMemory(verificador);
        }
    }

    public async Task<ResultadoVerificacionOffline> VerificarAccesoOfflineAsync(
        string correo,
        string contrasena,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(correo) || string.IsNullOrEmpty(contrasena))
        {
            return CrearRechazo(MotivoRechazoOffline.ParametrosInvalidos);
        }

        byte[]? claveDispositivo = null;
        byte[]? salt = null;
        byte[]? verificadorGuardado = null;
        byte[]? verificadorCandidato = null;

        try
        {
            string? keyBase64;
            string? recordJson;
            string? lockoutJson;

            try
            {
                var leidas = await LeerTresClavesOfflineAsync().ConfigureAwait(false);
                keyBase64 = leidas.KeyBase64;
                recordJson = leidas.RecordJson;
                lockoutJson = leidas.LockoutJson;
            }
            catch (Exception ex)
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] VERIFY_STAGE=read_ex ex={ex.GetType().Name}");
                var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
                return CrearRechazo(
                    MotivoRechazoOffline.AlmacenamientoCorruptoOInaccesible,
                    requiereRevocacionSeguridad: true,
                    revocacionConfirmada: rev.Exito);
            }

            // Primera vez en el dispositivo (ninguna de las 3 claves existe)
            AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] OFF_AUTH_STORAGE_STATE k={(keyBase64 is not null ? 1 : 0)} r={(recordJson is not null ? 1 : 0)} l={(lockoutJson is not null ? 1 : 0)}");
            if (keyBase64 is null && recordJson is null && lockoutJson is null)
            {
                return CrearRechazo(MotivoRechazoOffline.NoHabilitadoEnDispositivo);
            }

            // OBS-OFF-03: Nunca regenerar clave ausente ni asumir 0 intentos ante contador faltante.
            if (string.IsNullOrWhiteSpace(keyBase64) ||
                string.IsNullOrWhiteSpace(recordJson) ||
                string.IsNullOrWhiteSpace(lockoutJson))
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] VERIFY_STAGE=partial_keys");
                var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
                return CrearRechazo(
                    MotivoRechazoOffline.AlmacenamientoCorruptoOInaccesible,
                    requiereRevocacionSeguridad: true,
                    revocacionConfirmada: rev.Exito);
            }

            if (!IntentarDecodificarBytesExactos(keyBase64, LongitudClaveDispositivoBytes, out claveDispositivo))
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] VERIFY_STAGE=key_decode_fail");
                var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
                return CrearRechazo(
                    MotivoRechazoOffline.AlmacenamientoCorruptoOInaccesible,
                    requiereRevocacionSeguridad: true,
                    revocacionConfirmada: rev.Exito);
            }

            RegistroAutorizacionOfflineDto? registro;
            EstadoIntentosOfflineDto? bloqueo;
            try
            {
                registro = JsonSerializer.Deserialize<RegistroAutorizacionOfflineDto>(recordJson, JsonOptions);
                bloqueo = JsonSerializer.Deserialize<EstadoIntentosOfflineDto>(lockoutJson, JsonOptions);
            }
            catch
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] VERIFY_STAGE=json_fail");
                var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
                return CrearRechazo(
                    MotivoRechazoOffline.AlmacenamientoCorruptoOInaccesible,
                    requiereRevocacionSeguridad: true,
                    revocacionConfirmada: rev.Exito);
            }

            if (registro is null || bloqueo is null ||
                !ValidarEstructuraYMacRegistro(claveDispositivo!, registro, out salt, out verificadorGuardado) ||
                !ValidarEstructuraYMacBloqueo(claveDispositivo!, bloqueo) ||
                !string.Equals(registro.RecordId, bloqueo.RecordId, StringComparison.Ordinal) ||
                !string.Equals(registro.Uid, bloqueo.Uid, StringComparison.Ordinal) ||
                registro.KeyEpoch != bloqueo.KeyEpoch)
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] VERIFY_STAGE=mac_or_struct_fail");
                var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
                return CrearRechazo(
                    MotivoRechazoOffline.AlmacenamientoCorruptoOInaccesible,
                    requiereRevocacionSeguridad: true,
                    revocacionConfirmada: rev.Exito);
            }

            if (registro.Revoked)
            {
                return CrearRechazo(MotivoRechazoOffline.AutorizacionRevocada);
            }

            if (bloqueo.LockedOutPermanently || bloqueo.FailedAttempts >= MaxIntentosFallidos)
            {
                var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
                return CrearRechazo(
                    MotivoRechazoOffline.BloqueoDefinitivoRevocado,
                    requiereRevocacionSeguridad: true,
                    revocacionConfirmada: rev.Exito);
            }

            var nowUtc = _reloj.UtcNow;
            var nowElapsedMs = _reloj.ElapsedMilliseconds;
            var lastOnlineUtc = new DateTime(registro.LastOnlineValidationUtcTicks, DateTimeKind.Utc);
            var lastObservedUtc = new DateTime(registro.LastObservedUtcTicks, DateTimeKind.Utc);

            // Evaluación temporal estricta (reloj y vigencia 30 días)
            var estadoReloj = EvaluarRelojInterno(
                nowUtc,
                nowElapsedMs,
                lastOnlineUtc,
                registro.ServerClockReferenceUtcTicks > 0,
                lastObservedUtc,
                registro.LastObservedElapsedMs);

            if (estadoReloj.AnomaliaReloj ||
                DetectaRetrocesoEnBloqueo(nowUtc, nowElapsedMs, bloqueo))
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] VERIFY_STAGE=clock_anomaly anomalia={estadoReloj.AnomaliaReloj}");
                return CrearRechazo(MotivoRechazoOffline.AnomaliaReloj);
            }

            if (estadoReloj.Expirado)
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] VERIFY_STAGE=expired");
                await AvanzarMarcaObservadaSiCorrespondeAsync(claveDispositivo!, registro, nowUtc, nowElapsedMs).ConfigureAwait(false);
                return CrearRechazo(MotivoRechazoOffline.AutorizacionExpirada);
            }

            // Verificar bloqueo temporal ANTES de ejecutar PBKDF2 (Sección 15: no ejecutar PBKDF2 ni ampliar bloqueo)
            if (bloqueo.LockoutUntilUtcTicks > 0)
            {
                var lockoutUntilUtc = new DateTime(bloqueo.LockoutUntilUtcTicks, DateTimeKind.Utc);
                if (nowUtc < lockoutUntilUtc)
                {
                    return CrearRechazo(
                        MotivoRechazoOffline.BloqueoTemporal,
                        esperaRestante: lockoutUntilUtc - nowUtc);
                }
            }

            // Verificar correspondencia de correo (sin revelar existencia de otro usuario)
            var emailNorm = NormalizarCorreo(correo);
            bool correoCoincide = CompararCadenasTiempoConstante(emailNorm, registro.EmailNormalized);

            if (!correoCoincide)
            {
                return await RegistrarIntentoFallidoAsync(claveDispositivo!, registro, bloqueo, nowUtc, nowElapsedMs).ConfigureAwait(false);
            }

            // Ejecutar PBKDF2-HMAC-SHA256 fuera del hilo UI
            var claveCopia = claveDispositivo!;
            var saltCopia = salt!;
            int iteraciones = registro.Iterations;
            string uidRegistro = registro.Uid;
            string emailRegistro = registro.EmailNormalized;

            verificadorCandidato = await Task.Run(
                () => DerivarVerificador(contrasena, saltCopia, iteraciones, claveCopia, uidRegistro, emailRegistro),
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            bool passwordValida = CryptographicOperations.FixedTimeEquals(verificadorCandidato, verificadorGuardado!);
            if (!passwordValida)
            {
                return await RegistrarIntentoFallidoAsync(claveDispositivo!, registro, bloqueo, nowUtc, nowElapsedMs).ConfigureAwait(false);
            }

            // Credenciales offline válidas: reiniciar intentos y avanzar LastObservedUtc SIN ampliar LastOnlineValidationUtc
            bloqueo.FailedAttempts = 0;
            bloqueo.LockoutUntilUtcTicks = 0;
            bloqueo.LastAttemptUtcTicks = 0;
            bloqueo.LastAttemptElapsedMs = 0;
            bloqueo.LockedOutPermanently = false;
            bloqueo.IntegrityMacBase64 = Convert.ToBase64String(CalcularMacBloqueo(claveDispositivo!, bloqueo));

            if (nowUtc.Ticks > registro.LastObservedUtcTicks)
            {
                registro.LastObservedUtcTicks = nowUtc.Ticks;
            }
            registro.LastObservedElapsedMs = nowElapsedMs;
            registro.IntegrityMacBase64 = Convert.ToBase64String(CalcularMacRegistro(claveDispositivo!, registro));

            try
            {
                var lockoutJsonNuevo = JsonSerializer.Serialize(bloqueo, JsonOptions);
                var recordJsonNuevo = JsonSerializer.Serialize(registro, JsonOptions);
                if (_almacen is AlmacenSeguroMauiOffline mauiAlmacen)
                {
                    await mauiAlmacen.SetManyAsync(new[]
                    {
                        new KeyValuePair<string, string>(KeyLockout, lockoutJsonNuevo),
                        new KeyValuePair<string, string>(KeyRecord, recordJsonNuevo)
                    }).ConfigureAwait(false);
                }
                else
                {
                    await _almacen.SetAsync(KeyLockout, lockoutJsonNuevo).ConfigureAwait(false);
                    await _almacen.SetAsync(KeyRecord, recordJsonNuevo).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AUTH-OFFLINE] Error actualizando estado tras verificación offline ({ex.GetType().Name}).");
                return CrearRechazo(MotivoRechazoOffline.AlmacenamientoCorruptoOInaccesible);
            }

            return new ResultadoVerificacionOffline(
                Autorizado: true,
                MotivoRechazo: MotivoRechazoOffline.Ninguno,
                Uid: registro.Uid,
                CorreoNormalizado: registro.EmailNormalized,
                LastOnlineValidationUtc: lastOnlineUtc,
                EsperaRestanteBloqueo: null,
                RequiereRevocacionSeguridad: false,
                RevocacionConfirmada: false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTH-OFFLINE] Error inesperado verificando acceso offline ({ex.GetType().Name}).");
            return CrearRechazo(MotivoRechazoOffline.AlmacenamientoCorruptoOInaccesible);
        }
        finally
        {
            if (claveDispositivo is not null) CryptographicOperations.ZeroMemory(claveDispositivo);
            if (salt is not null) CryptographicOperations.ZeroMemory(salt);
            if (verificadorGuardado is not null) CryptographicOperations.ZeroMemory(verificadorGuardado);
            if (verificadorCandidato is not null) CryptographicOperations.ZeroMemory(verificadorCandidato);
        }
    }

    public async Task<ResultadoRevocacionOffline> RevocarAutorizacionAsync()
    {
        bool todoEliminado = true;

        // 1. Destruir/eliminar primero K_device y los registros offline.
        //    Una clave previamente ausente (Remove == false) NO constituye fallo; la ausencia efectiva se valida en el paso 3.
        string[] claves = { KeyDeviceKey, KeyRecord, KeyLockout };
        if (_almacen is AlmacenSeguroMauiOffline mauiAlmacen)
        {
            try
            {
                await mauiAlmacen.RemoveManyAsync(claves).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                todoEliminado = false;
                Debug.WriteLine($"[AUTH-OFFLINE] Error eliminando lote de claves offline ({ex.GetType().Name}).");
            }
        }
        else
        {
            foreach (var clave in claves)
            {
                try
                {
                    await EliminarClaveAlmacenAsync(clave).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    todoEliminado = false;
                    Debug.WriteLine($"[AUTH-OFFLINE] Error eliminando clave '{clave}' ({ex.GetType().Name}).");
                }
            }
        }

        // 2 y 3. Verificar ausencia efectiva de las 3 claves (en un único acceso batch cuando sea posible).
        //        Si K_device aún existiera tras Remove, sobreescribir con clave aleatoria descartable y re-eliminar.
        if (_almacen is AlmacenSeguroMauiOffline mauiAlmacenVerif)
        {
            try
            {
                var restantes = await mauiAlmacenVerif.GetManyAsync(claves).ConfigureAwait(false);
                if (restantes.TryGetValue(KeyDeviceKey, out var keyRestante) && keyRestante is not null)
                {
                    byte[] reemplazo = new byte[LongitudClaveDispositivoBytes];
                    try
                    {
                        RandomNumberGenerator.Fill(reemplazo);
                        await mauiAlmacenVerif.SetAsync(KeyDeviceKey, Convert.ToBase64String(reemplazo)).ConfigureAwait(false);
                        await mauiAlmacenVerif.RemoveManyAsync(claves).ConfigureAwait(false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(reemplazo);
                    }

                    restantes = await mauiAlmacenVerif.GetManyAsync(claves).ConfigureAwait(false);
                }

                foreach (var clave in claves)
                {
                    if (restantes.TryGetValue(clave, out var valor) && valor is not null)
                    {
                        todoEliminado = false;
                    }
                }
            }
            catch (Exception ex)
            {
                todoEliminado = false;
                Debug.WriteLine($"[AUTH-OFFLINE] No se pudo verificar eliminación de claves offline ({ex.GetType().Name}).");
            }
        }
        else
        {
            bool deviceKeyConfirmadaAusente = false;
            try
            {
                var keyRestante = await _almacen.GetAsync(KeyDeviceKey).ConfigureAwait(false);
                if (keyRestante is null)
                {
                    deviceKeyConfirmadaAusente = true;
                }
                else
                {
                    byte[] reemplazo = new byte[LongitudClaveDispositivoBytes];
                    try
                    {
                        RandomNumberGenerator.Fill(reemplazo);
                        await _almacen.SetAsync(KeyDeviceKey, Convert.ToBase64String(reemplazo)).ConfigureAwait(false);
                        await EliminarClaveAlmacenAsync(KeyDeviceKey).ConfigureAwait(false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(reemplazo);
                    }
                }
            }
            catch (Exception ex)
            {
                todoEliminado = false;
                Debug.WriteLine($"[AUTH-OFFLINE] Error en verificación/sobrescritura de K_device ({ex.GetType().Name}).");
            }

            foreach (var clave in claves)
            {
                if (deviceKeyConfirmadaAusente && string.Equals(clave, KeyDeviceKey, StringComparison.Ordinal))
                    continue;

                try
                {
                    var restante = await _almacen.GetAsync(clave).ConfigureAwait(false);
                    if (restante is not null)
                    {
                        todoEliminado = false;
                    }
                }
                catch (Exception ex)
                {
                    todoEliminado = false;
                    Debug.WriteLine($"[AUTH-OFFLINE] No se pudo verificar eliminación de '{clave}' ({ex.GetType().Name}).");
                }
            }
        }

        Debug.WriteLine($"[OFF-AUTH] OFF_AUTH_REVOKED ok={todoEliminado}");
        return new ResultadoRevocacionOffline(Exito: todoEliminado, RequiereLimpiezaPendiente: !todoEliminado);
    }

    public async Task<ResultadoRevocacionOffline> RevocarAutorizacionSiCorreoCoincideAsync(string correo)
    {
        if (string.IsNullOrWhiteSpace(correo))
        {
            return new ResultadoRevocacionOffline(true, false);
        }

        byte[]? claveDispositivo = null;
        try
        {
            var keyBase64 = await _almacen.GetAsync(KeyDeviceKey).ConfigureAwait(false);
            var recordJson = await _almacen.GetAsync(KeyRecord).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(keyBase64) || string.IsNullOrWhiteSpace(recordJson))
            {
                return new ResultadoRevocacionOffline(true, false);
            }

            if (!IntentarDecodificarBytesExactos(keyBase64, LongitudClaveDispositivoBytes, out claveDispositivo))
            {
                return await RevocarAutorizacionAsync().ConfigureAwait(false);
            }

            var registro = JsonSerializer.Deserialize<RegistroAutorizacionOfflineDto>(recordJson, JsonOptions);
            if (registro is null || !ValidarEstructuraYMacRegistro(claveDispositivo!, registro, out var saltTmp, out var verTmp))
            {
                return await RevocarAutorizacionAsync().ConfigureAwait(false);
            }

            if (saltTmp is not null) CryptographicOperations.ZeroMemory(saltTmp);
            if (verTmp is not null) CryptographicOperations.ZeroMemory(verTmp);

            var correoObjetivo = NormalizarCorreo(correo);
            if (CompararCadenasTiempoConstante(correoObjetivo, registro.EmailNormalized))
            {
                return await RevocarAutorizacionAsync().ConfigureAwait(false);
            }

            // No revocar la autorización de una cuenta A por una solicitud sobre una cuenta B no relacionada.
            return new ResultadoRevocacionOffline(true, false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTH-OFFLINE] Error evaluando revocación por correo ({ex.GetType().Name}).");
            return new ResultadoRevocacionOffline(false, true);
        }
        finally
        {
            if (claveDispositivo is not null) CryptographicOperations.ZeroMemory(claveDispositivo);
        }
    }

    public async Task<bool> TieneAutorizacionLocalActivaAsync()
    {
        byte[]? claveDispositivo = null;
        byte[]? salt = null;
        byte[]? ver = null;
        try
        {
            var leidas = await LeerTresClavesOfflineAsync().ConfigureAwait(false);
            var keyBase64 = leidas.KeyBase64;
            var recordJson = leidas.RecordJson;
            var lockoutJson = leidas.LockoutJson;

            if (string.IsNullOrWhiteSpace(keyBase64) ||
                string.IsNullOrWhiteSpace(recordJson) ||
                string.IsNullOrWhiteSpace(lockoutJson))
            {
                return false;
            }

            if (!IntentarDecodificarBytesExactos(keyBase64, LongitudClaveDispositivoBytes, out claveDispositivo))
                return false;

            var registro = JsonSerializer.Deserialize<RegistroAutorizacionOfflineDto>(recordJson, JsonOptions);
            var bloqueo = JsonSerializer.Deserialize<EstadoIntentosOfflineDto>(lockoutJson, JsonOptions);
            if (registro is null || bloqueo is null)
                return false;

            if (!ValidarEstructuraYMacRegistro(claveDispositivo!, registro, out salt, out ver) ||
                !ValidarEstructuraYMacBloqueo(claveDispositivo!, bloqueo) ||
                !string.Equals(registro.RecordId, bloqueo.RecordId, StringComparison.Ordinal) ||
                !string.Equals(registro.Uid, bloqueo.Uid, StringComparison.Ordinal) ||
                registro.KeyEpoch != bloqueo.KeyEpoch)
            {
                return false;
            }

            if (registro.Revoked || bloqueo.LockedOutPermanently || bloqueo.FailedAttempts >= MaxIntentosFallidos)
                return false;

            var estado = EvaluarRelojInterno(
                _reloj.UtcNow,
                _reloj.ElapsedMilliseconds,
                new DateTime(registro.LastOnlineValidationUtcTicks, DateTimeKind.Utc),
                registro.ServerClockReferenceUtcTicks > 0,
                new DateTime(registro.LastObservedUtcTicks, DateTimeKind.Utc),
                registro.LastObservedElapsedMs);

            return estado.EsValido;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (claveDispositivo is not null) CryptographicOperations.ZeroMemory(claveDispositivo);
            if (salt is not null) CryptographicOperations.ZeroMemory(salt);
            if (ver is not null) CryptographicOperations.ZeroMemory(ver);
        }
    }

    public EstadoRelojSesionOffline EvaluarVigenciaYRelojEnMemoria(
        DateTime ultimaValidacionOnlineUtc,
        DateTime ultimaObservacionUtc,
        long ultimaObservacionElapsedMs)
    {
        if (ultimaValidacionOnlineUtc == default || ultimaObservacionUtc == default)
        {
            return new EstadoRelojSesionOffline(EsValido: false, Expirado: true, AnomaliaReloj: false);
        }

        return EvaluarRelojInterno(
            _reloj.UtcNow,
            _reloj.ElapsedMilliseconds,
            ultimaValidacionOnlineUtc.ToUniversalTime(),
            tieneReferenciaServidor: true,
            ultimaObservacionUtc.ToUniversalTime(),
            ultimaObservacionElapsedMs);
    }

    private async Task<ResultadoVerificacionOffline> RegistrarIntentoFallidoAsync(
        byte[] claveDispositivo,
        RegistroAutorizacionOfflineDto registro,
        EstadoIntentosOfflineDto bloqueo,
        DateTime nowUtc,
        long nowElapsedMs)
    {
        bloqueo.FailedAttempts++;
        bloqueo.LastAttemptUtcTicks = nowUtc.Ticks;
        bloqueo.LastAttemptElapsedMs = nowElapsedMs;

        if (bloqueo.FailedAttempts >= MaxIntentosFallidos)
        {
            bloqueo.LockedOutPermanently = true;
            bloqueo.LockoutUntilUtcTicks = 0;

            var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
            return CrearRechazo(
                MotivoRechazoOffline.BloqueoDefinitivoRevocado,
                requiereRevocacionSeguridad: true,
                revocacionConfirmada: rev.Exito);
        }

        var espera = ObtenerEsperaProgresiva(bloqueo.FailedAttempts);
        bloqueo.LockoutUntilUtcTicks = espera > TimeSpan.Zero
            ? (nowUtc + espera).Ticks
            : 0;
        bloqueo.IntegrityMacBase64 = Convert.ToBase64String(CalcularMacBloqueo(claveDispositivo, bloqueo));

        try
        {
            var lockoutJson = JsonSerializer.Serialize(bloqueo, JsonOptions);
            await _almacen.SetAsync(KeyLockout, lockoutJson).ConfigureAwait(false);

            // Verificación de lectura posterior para impedir ataques con contador congelado (OBS-OFF-03)
            var lectura = await _almacen.GetAsync(KeyLockout).ConfigureAwait(false);
            if (!string.Equals(lectura, lockoutJson, StringComparison.Ordinal))
            {
                var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
                return CrearRechazo(
                    MotivoRechazoOffline.ErrorPersistenciaBloqueo,
                    requiereRevocacionSeguridad: true,
                    revocacionConfirmada: rev.Exito);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTH-OFFLINE] Fallo persistiendo contador de intentos ({ex.GetType().Name}).");
            var rev = await RevocarAutorizacionAsync().ConfigureAwait(false);
            return CrearRechazo(
                MotivoRechazoOffline.ErrorPersistenciaBloqueo,
                requiereRevocacionSeguridad: true,
                revocacionConfirmada: rev.Exito);
        }

        await AvanzarMarcaObservadaSiCorrespondeAsync(claveDispositivo, registro, nowUtc, nowElapsedMs).ConfigureAwait(false);

        return CrearRechazo(
            MotivoRechazoOffline.CredencialesInvalidas,
            esperaRestante: espera > TimeSpan.Zero ? espera : null);
    }

    private async Task AvanzarMarcaObservadaSiCorrespondeAsync(
        byte[] claveDispositivo,
        RegistroAutorizacionOfflineDto registro,
        DateTime nowUtc,
        long nowElapsedMs)
    {
        if (nowUtc.Ticks <= registro.LastObservedUtcTicks && nowElapsedMs >= registro.LastObservedElapsedMs)
            return;

        try
        {
            if (nowUtc.Ticks > registro.LastObservedUtcTicks)
            {
                registro.LastObservedUtcTicks = nowUtc.Ticks;
            }
            registro.LastObservedElapsedMs = nowElapsedMs;
            registro.IntegrityMacBase64 = Convert.ToBase64String(CalcularMacRegistro(claveDispositivo, registro));
            var json = JsonSerializer.Serialize(registro, JsonOptions);
            await _almacen.SetAsync(KeyRecord, json).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTH-OFFLINE] No se pudo actualizar LastObservedUtc ({ex.GetType().Name}).");
        }
    }

    private async Task<bool> VerificarPersistenciaCompletaAsync(
        byte[] claveEsperada,
        string uidEsperado,
        string emailEsperado,
        string recordIdEsperado,
        long epochEsperado)
    {
        byte[]? keyLeida = null;
        byte[]? salt = null;
        byte[]? ver = null;
        try
        {
            var leidas = await LeerTresClavesOfflineAsync().ConfigureAwait(false);
            var keyBase64 = leidas.KeyBase64;
            var recordJson = leidas.RecordJson;
            var lockoutJson = leidas.LockoutJson;

            if (string.IsNullOrWhiteSpace(keyBase64) ||
                string.IsNullOrWhiteSpace(recordJson) ||
                string.IsNullOrWhiteSpace(lockoutJson))
            {
                return false;
            }

            if (!IntentarDecodificarBytesExactos(keyBase64, LongitudClaveDispositivoBytes, out keyLeida) ||
                !CryptographicOperations.FixedTimeEquals(keyLeida!, claveEsperada))
            {
                return false;
            }

            var registro = JsonSerializer.Deserialize<RegistroAutorizacionOfflineDto>(recordJson, JsonOptions);
            var bloqueo = JsonSerializer.Deserialize<EstadoIntentosOfflineDto>(lockoutJson, JsonOptions);
            if (registro is null || bloqueo is null)
                return false;

            return ValidarEstructuraYMacRegistro(keyLeida!, registro, out salt, out ver) &&
                   ValidarEstructuraYMacBloqueo(keyLeida!, bloqueo) &&
                   string.Equals(registro.Uid, uidEsperado, StringComparison.Ordinal) &&
                   string.Equals(registro.EmailNormalized, emailEsperado, StringComparison.Ordinal) &&
                   string.Equals(registro.RecordId, recordIdEsperado, StringComparison.Ordinal) &&
                   string.Equals(bloqueo.RecordId, recordIdEsperado, StringComparison.Ordinal) &&
                   string.Equals(bloqueo.Uid, uidEsperado, StringComparison.Ordinal) &&
                   registro.KeyEpoch == epochEsperado &&
                   bloqueo.KeyEpoch == epochEsperado &&
                   !registro.Revoked &&
                   bloqueo.FailedAttempts == 0 &&
                   !bloqueo.LockedOutPermanently;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (keyLeida is not null) CryptographicOperations.ZeroMemory(keyLeida);
            if (salt is not null) CryptographicOperations.ZeroMemory(salt);
            if (ver is not null) CryptographicOperations.ZeroMemory(ver);
        }
    }

    private async Task<long> CalcularSiguienteEpochAsync(DateTime nowUtc)
    {
        long baseEpoch = Math.Max(1L, nowUtc.Ticks);
        try
        {
            var recordJson = await _almacen.GetAsync(KeyRecord).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(recordJson))
            {
                var previo = JsonSerializer.Deserialize<RegistroAutorizacionOfflineDto>(recordJson, JsonOptions);
                if (previo is not null && previo.KeyEpoch >= baseEpoch)
                {
                    return previo.KeyEpoch + 1;
                }
            }
        }
        catch
        {
            // Ignorar registros corruptos previos; usar baseEpoch monotónico en ticks UTC
        }

        return baseEpoch;
    }

    internal static TimeSpan ObtenerEsperaProgresiva(int intentosFallidos)
    {
        return intentosFallidos switch
        {
            <= 3 => TimeSpan.Zero,
            4 => TimeSpan.FromSeconds(30),
            5 => TimeSpan.FromMinutes(2),
            6 => TimeSpan.FromMinutes(5),
            7 => TimeSpan.FromMinutes(15),
            8 or 9 => TimeSpan.FromMinutes(30),
            _ => TimeSpan.FromMinutes(30)
        };
    }

    private static EstadoRelojSesionOffline EvaluarRelojInterno(
        DateTime nowUtc,
        long nowElapsedMs,
        DateTime lastOnlineUtc,
        bool tieneReferenciaServidor,
        DateTime lastObservedUtc,
        long lastObservedElapsedMs)
    {
        if (!EsFechaPlausible(nowUtc) || !EsFechaPlausible(lastOnlineUtc) || !EsFechaPlausible(lastObservedUtc))
        {
            return new EstadoRelojSesionOffline(EsValido: false, Expirado: false, AnomaliaReloj: true);
        }

        // 1. Retroceso del reloj respecto a la marca de agua alta observada
        if (nowUtc + ToleranciaDerivaReloj < lastObservedUtc)
        {
            return new EstadoRelojSesionOffline(EsValido: false, Expirado: false, AnomaliaReloj: true);
        }

        // 2. Retroceso del reloj respecto a la última validación online
        var toleranciaValidacion = tieneReferenciaServidor ? ToleranciaDesfaseServidor : ToleranciaDerivaReloj;
        if (nowUtc + toleranciaValidacion < lastOnlineUtc)
        {
            return new EstadoRelojSesionOffline(EsValido: false, Expirado: false, AnomaliaReloj: true);
        }

        // 3. Coherencia monotónica dentro del mismo arranque del sistema operativo
        if (lastObservedElapsedMs > 0 && nowElapsedMs >= lastObservedElapsedMs)
        {
            long deltaMs = nowElapsedMs - lastObservedElapsedMs;
            var utcMinimoEsperado = lastObservedUtc + TimeSpan.FromMilliseconds(deltaMs) - ToleranciaDerivaReloj;
            if (nowUtc < utcMinimoEsperado)
            {
                return new EstadoRelojSesionOffline(EsValido: false, Expirado: false, AnomaliaReloj: true);
            }
        }

        // 4. Vigencia máxima de 30 días calendario en UTC
        if ((nowUtc - lastOnlineUtc) > TimeSpan.FromDays(MaxDiasOffline))
        {
            return new EstadoRelojSesionOffline(EsValido: false, Expirado: true, AnomaliaReloj: false);
        }

        return new EstadoRelojSesionOffline(EsValido: true, Expirado: false, AnomaliaReloj: false);
    }

    private static bool DetectaRetrocesoEnBloqueo(
        DateTime nowUtc,
        long nowElapsedMs,
        EstadoIntentosOfflineDto bloqueo)
    {
        if (bloqueo.LastAttemptUtcTicks <= 0)
            return false;

        var lastAttemptUtc = new DateTime(bloqueo.LastAttemptUtcTicks, DateTimeKind.Utc);
        if (!EsFechaPlausible(lastAttemptUtc))
            return true;

        if (nowUtc + ToleranciaDerivaReloj < lastAttemptUtc)
            return true;

        if (bloqueo.LastAttemptElapsedMs > 0 && nowElapsedMs >= bloqueo.LastAttemptElapsedMs)
        {
            long deltaMs = nowElapsedMs - bloqueo.LastAttemptElapsedMs;
            var utcMinimoEsperado = lastAttemptUtc + TimeSpan.FromMilliseconds(deltaMs) - ToleranciaDerivaReloj;
            if (nowUtc < utcMinimoEsperado)
                return true;
        }

        return false;
    }

    private async Task<(string? KeyBase64, string? RecordJson, string? LockoutJson)> LeerTresClavesOfflineAsync()
    {
        if (_almacen is AlmacenSeguroMauiOffline mauiAlmacen)
        {
            var dict = await mauiAlmacen.GetManyAsync(new[] { KeyDeviceKey, KeyRecord, KeyLockout }).ConfigureAwait(false);
            dict.TryGetValue(KeyDeviceKey, out var k);
            dict.TryGetValue(KeyRecord, out var r);
            dict.TryGetValue(KeyLockout, out var l);
            return (k, r, l);
        }

        var keyBase64 = await _almacen.GetAsync(KeyDeviceKey).ConfigureAwait(false);
        var recordJson = await _almacen.GetAsync(KeyRecord).ConfigureAwait(false);
        var lockoutJson = await _almacen.GetAsync(KeyLockout).ConfigureAwait(false);
        return (keyBase64, recordJson, lockoutJson);
    }

    private static byte[] CalcularVerificadorDesdeClaveDerivada(
        byte[] dk,
        byte[] claveDispositivo,
        string uid,
        string emailNormalizado)
    {
        byte[] cargaVerificador = ConstruirCargaCanonica(w =>
        {
            w.WriteString(DominioVerificador);
            w.WriteInt32(SchemaVersionActual);
            w.WriteString(uid);
            w.WriteString(emailNormalizado);
            w.WriteBytes(dk);
        });
        try
        {
            return HMACSHA256.HashData(claveDispositivo, cargaVerificador);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cargaVerificador);
        }
    }

    private static byte[] DerivarVerificador(
        string contrasena,
        byte[] salt,
        int iteraciones,
        byte[] claveDispositivo,
        string uid,
        string emailNormalizado)
    {
        byte[] passwordBytes = Encoding.UTF8.GetBytes(contrasena);
        byte[]? dk = null;
        try
        {
            dk = Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes,
                salt,
                iteraciones,
                HashAlgorithmName.SHA256,
                LongitudClaveDerivadaBytes);

            return CalcularVerificadorDesdeClaveDerivada(dk, claveDispositivo, uid, emailNormalizado);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            if (dk is not null) CryptographicOperations.ZeroMemory(dk);
        }
    }

    private static byte[] CalcularMacRegistro(byte[] claveDispositivo, RegistroAutorizacionOfflineDto r)
    {
        var carga = ConstruirCargaCanonica(w =>
        {
            w.WriteString(DominioRegistro);
            w.WriteInt32(r.SchemaVersion);
            w.WriteString(r.Algorithm);
            w.WriteInt32(r.Iterations);
            w.WriteString(r.RecordId);
            w.WriteInt64(r.KeyEpoch);
            w.WriteString(r.Uid);
            w.WriteString(r.EmailNormalized);
            w.WriteString(r.SaltBase64);
            w.WriteString(r.VerifierBase64);
            w.WriteInt64(r.LastOnlineValidationUtcTicks);
            w.WriteInt64(r.ServerClockReferenceUtcTicks);
            w.WriteInt64(r.LastObservedUtcTicks);
            w.WriteInt64(r.LastObservedElapsedMs);
            w.WriteBool(r.Revoked);
        });

        try
        {
            return HMACSHA256.HashData(claveDispositivo, carga);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(carga);
        }
    }

    private static byte[] CalcularMacBloqueo(byte[] claveDispositivo, EstadoIntentosOfflineDto b)
    {
        var carga = ConstruirCargaCanonica(w =>
        {
            w.WriteString(DominioBloqueo);
            w.WriteInt32(b.SchemaVersion);
            w.WriteString(b.RecordId);
            w.WriteInt64(b.KeyEpoch);
            w.WriteString(b.Uid);
            w.WriteInt32(b.FailedAttempts);
            w.WriteInt64(b.LockoutUntilUtcTicks);
            w.WriteInt64(b.LastAttemptUtcTicks);
            w.WriteInt64(b.LastAttemptElapsedMs);
            w.WriteBool(b.LockedOutPermanently);
        });

        try
        {
            return HMACSHA256.HashData(claveDispositivo, carga);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(carga);
        }
    }

    private static bool ValidarEstructuraYMacRegistro(
        byte[] claveDispositivo,
        RegistroAutorizacionOfflineDto r,
        out byte[]? salt,
        out byte[]? verificador)
    {
        salt = null;
        verificador = null;

        if (r.SchemaVersion != SchemaVersionActual ||
            !string.Equals(r.Algorithm, AlgoritmoActual, StringComparison.Ordinal) ||
            r.Iterations < IteracionesMinimasAutorizadas ||
            r.Iterations > IteracionesMaximasAdmitidas ||
            string.IsNullOrWhiteSpace(r.RecordId) ||
            r.KeyEpoch <= 0 ||
            !EsUidValido(r.Uid) ||
            string.IsNullOrWhiteSpace(r.EmailNormalized) ||
            r.LastOnlineValidationUtcTicks <= 0 ||
            r.LastObservedUtcTicks <= 0 ||
            r.LastObservedElapsedMs < 0)
        {
            return false;
        }

        if (!IntentarDecodificarBytesExactos(r.SaltBase64, LongitudSaltBytes, out salt) ||
            !IntentarDecodificarBytesExactos(r.VerifierBase64, LongitudClaveDerivadaBytes, out verificador) ||
            !IntentarDecodificarBytesExactos(r.IntegrityMacBase64, 32, out var macGuardado))
        {
            if (salt is not null) CryptographicOperations.ZeroMemory(salt);
            if (verificador is not null) CryptographicOperations.ZeroMemory(verificador);
            salt = null;
            verificador = null;
            return false;
        }

        byte[] macCalculado = CalcularMacRegistro(claveDispositivo, r);
        try
        {
            bool valido = CryptographicOperations.FixedTimeEquals(macCalculado, macGuardado!);
            if (!valido)
            {
                CryptographicOperations.ZeroMemory(salt!);
                CryptographicOperations.ZeroMemory(verificador!);
                salt = null;
                verificador = null;
            }
            return valido;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macCalculado);
            CryptographicOperations.ZeroMemory(macGuardado!);
        }
    }

    private static bool ValidarEstructuraYMacBloqueo(byte[] claveDispositivo, EstadoIntentosOfflineDto b)
    {
        if (b.SchemaVersion != SchemaVersionActual ||
            string.IsNullOrWhiteSpace(b.RecordId) ||
            b.KeyEpoch <= 0 ||
            !EsUidValido(b.Uid) ||
            b.FailedAttempts < 0 ||
            b.FailedAttempts > MaxIntentosFallidos ||
            b.LockoutUntilUtcTicks < 0 ||
            b.LastAttemptUtcTicks < 0 ||
            b.LastAttemptElapsedMs < 0)
        {
            return false;
        }

        if (!IntentarDecodificarBytesExactos(b.IntegrityMacBase64, 32, out var macGuardado))
        {
            return false;
        }

        byte[] macCalculado = CalcularMacBloqueo(claveDispositivo, b);
        try
        {
            return CryptographicOperations.FixedTimeEquals(macCalculado, macGuardado!);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macCalculado);
            CryptographicOperations.ZeroMemory(macGuardado!);
        }
    }

    private Task<bool> EliminarClaveAlmacenAsync(string clave)
    {
        if (_almacen is AlmacenSeguroMauiOffline mauiAlmacen)
        {
            return mauiAlmacen.RemoveAsync(clave);
        }

        return Task.FromResult(_almacen.Remove(clave));
    }

    private async Task IntentarEliminarClaveAsync(string clave)
    {
        try
        {
            await EliminarClaveAlmacenAsync(clave).ConfigureAwait(false);
        }
        catch
        {
            // Se validará con lectura posterior o revocación fail-closed
        }
    }

    private static bool EsUidValido(string? uid)
    {
        return !string.IsNullOrWhiteSpace(uid) &&
               !string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizarCorreo(string correo) => correo.Trim().ToLowerInvariant();

    private static bool EsFechaPlausible(DateTime utc)
    {
        return utc.Year >= 2024 && utc.Year <= 2100;
    }

    private static bool IntentarDecodificarBytesExactos(string? base64, int longitudEsperada, out byte[]? bytes)
    {
        bytes = null;
        if (string.IsNullOrWhiteSpace(base64))
            return false;

        try
        {
            var decodificado = Convert.FromBase64String(base64);
            if (decodificado.Length != longitudEsperada)
            {
                CryptographicOperations.ZeroMemory(decodificado);
                return false;
            }

            bytes = decodificado;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool CompararCadenasTiempoConstante(string a, string b)
    {
        byte[] hashA = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        byte[] hashB = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        try
        {
            return CryptographicOperations.FixedTimeEquals(hashA, hashB) &&
                   string.Equals(a, b, StringComparison.Ordinal);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hashA);
            CryptographicOperations.ZeroMemory(hashB);
        }
    }

    private static ResultadoVerificacionOffline CrearRechazo(
        MotivoRechazoOffline motivo,
        TimeSpan? esperaRestante = null,
        bool requiereRevocacionSeguridad = false,
        bool revocacionConfirmada = false)
    {
        return new ResultadoVerificacionOffline(
            Autorizado: false,
            MotivoRechazo: motivo,
            Uid: null,
            CorreoNormalizado: null,
            LastOnlineValidationUtc: default,
            EsperaRestanteBloqueo: esperaRestante,
            RequiereRevocacionSeguridad: requiereRevocacionSeguridad,
            RevocacionConfirmada: revocacionConfirmada);
    }

    private static byte[] ConstruirCargaCanonica(Action<EscritorCanonico> escribir)
    {
        using var ms = new MemoryStream(256);
        var escritor = new EscritorCanonico(ms);
        escribir(escritor);
        return ms.ToArray();
    }

    private readonly struct EscritorCanonico
    {
        private readonly MemoryStream _stream;

        public EscritorCanonico(MemoryStream stream)
        {
            _stream = stream;
        }

        public void WriteInt32(int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, value);
            _stream.Write(buf);
        }

        public void WriteInt64(long value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(buf, value);
            _stream.Write(buf);
        }

        public void WriteBool(bool value)
        {
            _stream.WriteByte(value ? (byte)1 : (byte)0);
        }

        public void WriteString(string? value)
        {
            var texto = value ?? string.Empty;
            byte[] bytes = Encoding.UTF8.GetBytes(texto);
            WriteInt32(bytes.Length);
            _stream.Write(bytes, 0, bytes.Length);
        }

        public void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            WriteInt32(bytes.Length);
            _stream.Write(bytes);
        }
    }
}
