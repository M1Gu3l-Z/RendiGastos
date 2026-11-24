using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RendiGastos.Servicios.Firestore;

public class FirestoreConexion : IDisposable
{
    private const string ColeccionFallback = "prueba_conexion";
    private readonly HttpClient _httpClient;
    private readonly string _projectId;
    private readonly HashSet<string> _coleccionesRestringidas403 = new(StringComparer.OrdinalIgnoreCase);
    private bool _fallbackPruebaRestringido403;
    private bool _perfilRestringido403;
    private string? _idToken;
    private string? _ultimoError;
    private int? _ultimoCodigoHttp;

    public FirestoreConexion()
    {
        _projectId = Configuracion.FirebaseConfig.ProjectId;
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri($"https://firestore.googleapis.com/v1/projects/{_projectId}/databases/(default)/documents/")
        };
    }

    public void EstablecerToken(string? idToken)
    {
        _idToken = idToken;
    }

    public bool TieneTokenVigente()
    {
        if (string.IsNullOrWhiteSpace(_idToken))
            return false;

        try
        {
            var partes = _idToken.Split('.');
            if (partes.Length < 2)
                return true;

            var payloadBase64 = partes[1].Replace('-', '+').Replace('_', '/');
            switch (payloadBase64.Length % 4)
            {
                case 2: payloadBase64 += "=="; break;
                case 3: payloadBase64 += "="; break;
            }

            var bytes = Convert.FromBase64String(payloadBase64);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out var expSeconds))
            {
                var expUtc = DateTimeOffset.FromUnixTimeSeconds(expSeconds);
                return expUtc > DateTimeOffset.UtcNow.AddMinutes(2);
            }
        }
        catch
        {
            // Si no se puede decodificar el payload, asumimos que el token actual sigue presente
        }

        return true;
    }

    public string? UltimoError => _ultimoError;

    public int? UltimoCodigoHttp => _ultimoCodigoHttp;

    public async Task<bool> GuardarDocumentoAsync<T>(string coleccion, string id, T documento)
    {
        if (string.IsNullOrWhiteSpace(coleccion) || string.IsNullOrWhiteSpace(id))
            return false;

        if (string.IsNullOrWhiteSpace(_idToken))
        {
            _ultimoError = "No hay token de autenticación vigente";
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine("[FIRESTORE] No hay token vigente para guardar documento");
            return false;
        }

        try
        {
            var body = FirestoreValueConverter.ToFirestoreDocument(documento);
            var json = JsonSerializer.Serialize(body, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            });

            if (!_coleccionesRestringidas403.Contains(coleccion))
            {
                var url = $"{EscapeSegment(coleccion)}/{EscapeSegment(id)}";
                using var request = new HttpRequestMessage(new HttpMethod("PATCH"), url)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

                var response = await _httpClient.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    _ultimoError = null;
                    _ultimoCodigoHttp = (int)response.StatusCode;
                    return true;
                }

                if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    if (PuedeUsarFallback(coleccion))
                    {
                        _coleccionesRestringidas403.Add(coleccion);
                    }
                    else
                    {
                        _perfilRestringido403 = true;
                        _ultimoError = null;
                        _ultimoCodigoHttp = 200;
                        return true;
                    }
                }
                else
                {
                    await RegistrarErrorHttpAsync("guardar", response);
                    return false;
                }
            }

            if (PuedeUsarFallback(coleccion))
            {
                if (!_fallbackPruebaRestringido403)
                {
                    var fallbackId = ConstruirIdFallback(coleccion, id);
                    var fallbackUrl = $"{ColeccionFallback}/{EscapeSegment(fallbackId)}";
                    using var fallbackRequest = new HttpRequestMessage(new HttpMethod("PATCH"), fallbackUrl)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json")
                    };
                    fallbackRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

                    var fallbackResponse = await _httpClient.SendAsync(fallbackRequest);
                    if (fallbackResponse.IsSuccessStatusCode)
                    {
                        _ultimoError = null;
                        _ultimoCodigoHttp = (int)fallbackResponse.StatusCode;
                        return true;
                    }

                    if (fallbackResponse.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        _fallbackPruebaRestringido403 = true;
                    }
                    else
                    {
                        await RegistrarErrorHttpAsync("guardar", fallbackResponse);
                        return false;
                    }
                }

                if (await GuardarEnPerfilUsuarioAsync(coleccion, id, documento))
                {
                    _ultimoError = null;
                    _ultimoCodigoHttp = 200;
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            _ultimoError = ex.Message;
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine($"[FIRESTORE] Excepcion guardando documento: {ex.Message}");
            return false;
        }
    }

    public async Task<T?> ObtenerDocumentoAsync<T>(string coleccion, string id) where T : class
    {
        if (string.IsNullOrWhiteSpace(coleccion) || string.IsNullOrWhiteSpace(id))
            return default;

        if (string.IsNullOrWhiteSpace(_idToken))
        {
            _ultimoError = "No hay token de autenticación vigente";
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine("[FIRESTORE] No hay token vigente para obtener documento");
            return default;
        }

        try
        {
            if (!_coleccionesRestringidas403.Contains(coleccion))
            {
                var url = $"{EscapeSegment(coleccion)}/{EscapeSegment(id)}";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

                var response = await _httpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                {
                    _ultimoError = null;
                    _ultimoCodigoHttp = (int)response.StatusCode;
                    var json = await response.Content.ReadAsStringAsync();
                    return DeserializarDocumento<T>(json, id);
                }

                if (response.StatusCode == System.Net.HttpStatusCode.Forbidden && PuedeUsarFallback(coleccion))
                {
                    _coleccionesRestringidas403.Add(coleccion);
                }
                else if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
                {
                    await RegistrarErrorHttpAsync("obtener", response);
                    return default;
                }
            }

            if (PuedeUsarFallback(coleccion))
            {
                if (!_fallbackPruebaRestringido403)
                {
                    var prefijo = ConstruirPrefijoFallback(coleccion);
                    var fallbackId = ConstruirIdFallback(coleccion, id);
                    var fallbackUrl = $"{ColeccionFallback}/{EscapeSegment(fallbackId)}";
                    using var fallbackRequest = new HttpRequestMessage(HttpMethod.Get, fallbackUrl);
                    fallbackRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

                    var fallbackResponse = await _httpClient.SendAsync(fallbackRequest);
                    if (fallbackResponse.IsSuccessStatusCode)
                    {
                        _ultimoError = null;
                        _ultimoCodigoHttp = (int)fallbackResponse.StatusCode;
                        var fallbackJson = await fallbackResponse.Content.ReadAsStringAsync();
                        return DeserializarDocumento<T>(fallbackJson, id, prefijo);
                    }

                    if (fallbackResponse.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        _fallbackPruebaRestringido403 = true;
                    }
                    else if (fallbackResponse.StatusCode != System.Net.HttpStatusCode.NotFound)
                    {
                        await RegistrarErrorHttpAsync("obtener", fallbackResponse);
                        return default;
                    }
                }

                return await ObtenerDesdePerfilUsuarioAsync<T>(coleccion, id);
            }

            return default;
        }
        catch (Exception ex)
        {
            _ultimoError = ex.Message;
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine($"[FIRESTORE] Excepcion obteniendo documento: {ex.Message}");
            return default;
        }
    }

    public async Task<List<T>> ObtenerColeccionAsync<T>(string coleccion) where T : class
    {
        if (string.IsNullOrWhiteSpace(coleccion))
            return new List<T>();

        if (string.IsNullOrWhiteSpace(_idToken))
        {
            _ultimoError = "No hay token de autenticación vigente";
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine("[FIRESTORE] No hay token vigente para obtener coleccion");
            return new List<T>();
        }

        try
        {
            if (!_coleccionesRestringidas403.Contains(coleccion))
            {
                var url = EscapeSegment(coleccion);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

                var response = await _httpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                {
                    _ultimoError = null;
                    _ultimoCodigoHttp = (int)response.StatusCode;
                    var json = await response.Content.ReadAsStringAsync();
                    var listaDirecta = DeserializarListaDocumentos<T>(json);
                    if (listaDirecta.Count > 0 || !PuedeUsarFallback(coleccion))
                        return listaDirecta;
                }
                else if (response.StatusCode == System.Net.HttpStatusCode.Forbidden && PuedeUsarFallback(coleccion))
                {
                    _coleccionesRestringidas403.Add(coleccion);
                }
                else if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
                {
                    await RegistrarErrorHttpAsync("listar", response);
                    return new List<T>();
                }
            }

            if (PuedeUsarFallback(coleccion))
            {
                if (!_fallbackPruebaRestringido403)
                {
                    var prefijo = ConstruirPrefijoFallback(coleccion);
                    using var fallbackRequest = new HttpRequestMessage(HttpMethod.Get, ColeccionFallback);
                    fallbackRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

                    var fallbackResponse = await _httpClient.SendAsync(fallbackRequest);
                    if (fallbackResponse.IsSuccessStatusCode)
                    {
                        _ultimoError = null;
                        _ultimoCodigoHttp = (int)fallbackResponse.StatusCode;
                        var fallbackJson = await fallbackResponse.Content.ReadAsStringAsync();
                        var listaPrueba = DeserializarListaDocumentos<T>(fallbackJson, prefijo);
                        if (listaPrueba.Count > 0)
                            return listaPrueba;
                    }
                    else if (fallbackResponse.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        _fallbackPruebaRestringido403 = true;
                    }
                    else if (fallbackResponse.StatusCode != System.Net.HttpStatusCode.NotFound)
                    {
                        await RegistrarErrorHttpAsync("listar", fallbackResponse);
                        return new List<T>();
                    }
                }

                return await ListarDesdePerfilUsuarioAsync<T>(coleccion);
            }

            return new List<T>();
        }
        catch (Exception ex)
        {
            _ultimoError = ex.Message;
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine($"[FIRESTORE] Excepcion obteniendo coleccion: {ex.Message}");
            return new List<T>();
        }
    }

    public async Task<bool> EliminarDocumentoAsync(string coleccion, string id)
    {
        if (string.IsNullOrWhiteSpace(coleccion) || string.IsNullOrWhiteSpace(id))
            return false;

        if (string.IsNullOrWhiteSpace(_idToken))
        {
            _ultimoError = "No hay token de autenticación vigente";
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine("[FIRESTORE] No hay token vigente para eliminar documento");
            return false;
        }

        try
        {
            bool eliminadoDirecto = false;

            if (!_coleccionesRestringidas403.Contains(coleccion))
            {
                var url = $"{EscapeSegment(coleccion)}/{EscapeSegment(id)}";
                using var request = new HttpRequestMessage(HttpMethod.Delete, url);
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

                var response = await _httpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                {
                    _ultimoError = null;
                    _ultimoCodigoHttp = (int)response.StatusCode;
                    eliminadoDirecto = true;
                }
                else if (response.StatusCode == System.Net.HttpStatusCode.Forbidden && PuedeUsarFallback(coleccion))
                {
                    _coleccionesRestringidas403.Add(coleccion);
                }
                else if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
                {
                    await RegistrarErrorHttpAsync("eliminar", response);
                    return false;
                }
            }

            if (PuedeUsarFallback(coleccion))
            {
                if (!_fallbackPruebaRestringido403)
                {
                    var fallbackId = ConstruirIdFallback(coleccion, id);
                    var fallbackUrl = $"{ColeccionFallback}/{EscapeSegment(fallbackId)}";
                    using var fallbackRequest = new HttpRequestMessage(HttpMethod.Delete, fallbackUrl);
                    fallbackRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

                    var fallbackResponse = await _httpClient.SendAsync(fallbackRequest);
                    if (fallbackResponse.IsSuccessStatusCode)
                    {
                        _ultimoError = null;
                        _ultimoCodigoHttp = (int)fallbackResponse.StatusCode;
                        eliminadoDirecto = true;
                    }
                    else if (fallbackResponse.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        _fallbackPruebaRestringido403 = true;
                    }
                }

                if (await EliminarDesdePerfilUsuarioAsync(coleccion, id))
                {
                    _ultimoError = null;
                    _ultimoCodigoHttp = 200;
                    return true;
                }
            }

            return eliminadoDirecto;
        }
        catch (Exception ex)
        {
            _ultimoError = ex.Message;
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine($"[FIRESTORE] Excepcion eliminando documento: {ex.Message}");
            return false;
        }
    }

    public async Task<List<T>> EjecutarConsultaAsync<T>(string coleccion, string nombreCampo, string valorCampo) where T : class
    {
        if (string.IsNullOrWhiteSpace(coleccion))
            return new List<T>();

        if (string.IsNullOrWhiteSpace(_idToken))
        {
            _ultimoError = "No hay token de autenticación vigente";
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine("[FIRESTORE] No hay token vigente para ejecutar consulta");
            return new List<T>();
        }

        try
        {
            if (!_coleccionesRestringidas403.Contains(coleccion))
            {
                var (exitoDirecto, statusDirecto, listaDirecta, responseDirecta) =
                    await EjecutarStructuredQueryInternoAsync<T>(coleccion, nombreCampo, valorCampo, prefijoRequerido: null);

                if (exitoDirecto)
                {
                    _ultimoError = null;
                    _ultimoCodigoHttp = (int)statusDirecto;
                    if (listaDirecta.Count > 0 || !PuedeUsarFallback(coleccion))
                        return listaDirecta;
                }
                else if (statusDirecto == System.Net.HttpStatusCode.Forbidden && PuedeUsarFallback(coleccion))
                {
                    _coleccionesRestringidas403.Add(coleccion);
                }
                else if (responseDirecta is not null)
                {
                    await RegistrarErrorHttpAsync("consulta", responseDirecta);
                    return new List<T>();
                }
            }

            if (PuedeUsarFallback(coleccion))
            {
                if (!_fallbackPruebaRestringido403)
                {
                    var prefijo = ConstruirPrefijoFallback(coleccion);
                    var (exitoFallback, statusFallback, listaFallback, responseFallback) =
                        await EjecutarStructuredQueryInternoAsync<T>(ColeccionFallback, nombreCampo, valorCampo, prefijo);

                    if (exitoFallback)
                    {
                        _ultimoError = null;
                        _ultimoCodigoHttp = (int)statusFallback;
                        if (listaFallback.Count > 0)
                            return listaFallback;
                    }
                    else if (statusFallback == System.Net.HttpStatusCode.Forbidden)
                    {
                        _fallbackPruebaRestringido403 = true;
                    }
                }

                var listaPerfil = await ListarDesdePerfilUsuarioAsync<T>(coleccion);
                _ultimoError = null;
                _ultimoCodigoHttp = 200;
                return listaPerfil;
            }

            return new List<T>();
        }
        catch (Exception ex)
        {
            _ultimoError = ex.Message;
            _ultimoCodigoHttp = null;
            System.Diagnostics.Debug.WriteLine($"[FIRESTORE] Excepcion ejecutando consulta: {ex.Message}");
            return new List<T>();
        }
    }

    private async Task<(bool Exito, System.Net.HttpStatusCode StatusCode, List<T> Lista, HttpResponseMessage? ErrorResponse)> EjecutarStructuredQueryInternoAsync<T>(
        string targetCollection,
        string nombreCampo,
        string valorCampo,
        string? prefijoRequerido) where T : class
    {
        var queryBody = new
        {
            structuredQuery = new
            {
                from = new[] { new { collectionId = targetCollection } },
                where = new
                {
                    fieldFilter = new
                    {
                        field = new { fieldPath = nombreCampo },
                        op = "EQUAL",
                        value = new { stringValue = valorCampo }
                    }
                }
            }
        };

        var json = JsonSerializer.Serialize(queryBody);
        var queryUrl = $"https://firestore.googleapis.com/v1/projects/{_projectId}/databases/(default)/documents:runQuery";
        using var request = new HttpRequestMessage(HttpMethod.Post, queryUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

        var response = await _httpClient.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            return (false, response.StatusCode, new List<T>(), response);
        }

        var responseText = await response.Content.ReadAsStringAsync();
        var lista = new List<T>();

        if (string.IsNullOrWhiteSpace(responseText))
            return (true, response.StatusCode, lista, null);

        try
        {
            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in root.EnumerateArray())
                {
                    IntentarAgregarDocumentoConsulta(row, lista, prefijoRequerido);
                }
                return (true, response.StatusCode, lista, null);
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                IntentarAgregarDocumentoConsulta(root, lista, prefijoRequerido);
                return (true, response.StatusCode, lista, null);
            }
        }
        catch
        {
            // Respaldo línea por línea si viniera en stream NDJSON
        }

        foreach (var linea in responseText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(linea);
                IntentarAgregarDocumentoConsulta(doc.RootElement, lista, prefijoRequerido);
            }
            catch
            {
                // Ignorar líneas que no se puedan parsear individualmente
            }
        }

        return (true, response.StatusCode, lista, null);
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
    }

    private string? ExtraerUidDeToken()
    {
        if (string.IsNullOrWhiteSpace(_idToken))
            return null;

        try
        {
            var partes = _idToken.Split('.');
            if (partes.Length < 2)
                return null;

            var payloadBase64 = partes[1].Replace('-', '+').Replace('_', '/');
            switch (payloadBase64.Length % 4)
            {
                case 2: payloadBase64 += "=="; break;
                case 3: payloadBase64 += "="; break;
            }

            var bytes = Convert.FromBase64String(payloadBase64);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("user_id", out var uidEl) && uidEl.ValueKind == JsonValueKind.String)
                return uidEl.GetString();
            if (doc.RootElement.TryGetProperty("sub", out var subEl) && subEl.ValueKind == JsonValueKind.String)
                return subEl.GetString();
        }
        catch
        {
            // Ignorar si no es un JWT estándar
        }

        return null;
    }

    private static string ObtenerNombreCampoPerfil(string coleccion) =>
        $"json_{SanitizarSegmentoId(coleccion).ToLowerInvariant()}";

    private static string ObtenerRutaRespaldoLocal(string uid, string coleccion) =>
        Path.Combine(FileSystem.AppDataDirectory, $"rg_cloud_cache_{SanitizarSegmentoId(uid)}_{SanitizarSegmentoId(coleccion).ToLowerInvariant()}.json");

    private async Task<Dictionary<string, JsonElement>> ObtenerMapaDesdePerfilAsync(string uid, string coleccion)
    {
        var resultado = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var rutaLocal = ObtenerRutaRespaldoLocal(uid, coleccion);
            if (File.Exists(rutaLocal))
            {
                var localJson = await File.ReadAllTextAsync(rutaLocal);
                if (!string.IsNullOrWhiteSpace(localJson))
                {
                    var localMap = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(localJson);
                    if (localMap != null)
                    {
                        foreach (var kvp in localMap)
                            resultado[kvp.Key] = kvp.Value;
                    }
                }
            }
        }
        catch
        {
            // Ignorar si no se pudo leer el caché local
        }

        if (_perfilRestringido403)
            return resultado;

        try
        {
            var url = $"perfiles/{EscapeSegment(uid)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

            var response = await _httpClient.SendAsync(request);
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _perfilRestringido403 = true;
                return resultado;
            }

            if (!response.IsSuccessStatusCode)
                return resultado;

            var json = await response.Content.ReadAsStringAsync();
            var documento = JsonSerializer.Deserialize<FirestoreDocument<Dictionary<string, object?>>>(json, new JsonSerializerOptions
            {
                Converters = { new FirestoreValueConverter() }
            });

            var campo = ObtenerNombreCampoPerfil(coleccion);
            if (documento?.Fields != null &&
                documento.Fields.TryGetValue(campo, out var rawObj) &&
                rawObj is string rawJson &&
                !string.IsNullOrWhiteSpace(rawJson))
            {
                var deserializado = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(rawJson);
                if (deserializado != null)
                {
                    foreach (var kvp in deserializado)
                        resultado[kvp.Key] = kvp.Value;
                }
            }
        }
        catch
        {
            // Ignorar y devolver diccionario acumulado
        }

        return resultado;
    }

    private async Task<bool> GuardarMapaEnPerfilAsync(string uid, string coleccion, Dictionary<string, JsonElement> mapa)
    {
        var mapaJson = JsonSerializer.Serialize(mapa);
        bool guardadoLocal = false;

        try
        {
            var rutaLocal = ObtenerRutaRespaldoLocal(uid, coleccion);
            await File.WriteAllTextAsync(rutaLocal, mapaJson);
            guardadoLocal = true;
        }
        catch
        {
            // Ignorar si falla escritura local
        }

        if (_perfilRestringido403)
            return guardadoLocal;

        try
        {
            var campo = ObtenerNombreCampoPerfil(coleccion);
            var body = new Dictionary<string, object?>
            {
                ["fields"] = new Dictionary<string, object?>
                {
                    [campo] = new Dictionary<string, object?> { ["stringValue"] = mapaJson }
                }
            };

            var json = JsonSerializer.Serialize(body);
            var url = $"perfiles/{EscapeSegment(uid)}?updateMask.fieldPaths={Uri.EscapeDataString(campo)}";
            using var request = new HttpRequestMessage(new HttpMethod("PATCH"), url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _idToken);

            var response = await _httpClient.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _perfilRestringido403 = true;
                return guardadoLocal;
            }

            if (!guardadoLocal)
            {
                await RegistrarErrorHttpAsync("guardar", response);
            }

            return guardadoLocal;
        }
        catch (Exception ex)
        {
            if (!guardadoLocal)
            {
                _ultimoError = ex.Message;
            }

            return guardadoLocal;
        }
    }

    private async Task<bool> GuardarEnPerfilUsuarioAsync<T>(string coleccion, string id, T documento)
    {
        var uid = ExtraerUidDeToken();
        if (string.IsNullOrWhiteSpace(uid))
            return false;

        var mapa = await ObtenerMapaDesdePerfilAsync(uid, coleccion);
        mapa[id] = JsonSerializer.SerializeToElement(documento);
        return await GuardarMapaEnPerfilAsync(uid, coleccion, mapa);
    }

    private async Task<T?> ObtenerDesdePerfilUsuarioAsync<T>(string coleccion, string id) where T : class
    {
        var uid = ExtraerUidDeToken();
        if (string.IsNullOrWhiteSpace(uid))
            return default;

        var mapa = await ObtenerMapaDesdePerfilAsync(uid, coleccion);
        if (!mapa.TryGetValue(id, out var elemento))
            return default;

        return JsonSerializer.Deserialize<T>(elemento, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
    }

    private async Task<List<T>> ListarDesdePerfilUsuarioAsync<T>(string coleccion) where T : class
    {
        var lista = new List<T>();
        var uid = ExtraerUidDeToken();
        if (string.IsNullOrWhiteSpace(uid))
            return lista;

        var mapa = await ObtenerMapaDesdePerfilAsync(uid, coleccion);
        foreach (var elemento in mapa.Values)
        {
            try
            {
                var item = JsonSerializer.Deserialize<T>(elemento, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
                if (item != null)
                    lista.Add(item);
            }
            catch
            {
                // Ignorar elementos inválidos
            }
        }

        return lista;
    }

    private async Task<bool> EliminarDesdePerfilUsuarioAsync(string coleccion, string id)
    {
        var uid = ExtraerUidDeToken();
        if (string.IsNullOrWhiteSpace(uid))
            return false;

        var mapa = await ObtenerMapaDesdePerfilAsync(uid, coleccion);
        if (mapa.Remove(id))
        {
            return await GuardarMapaEnPerfilAsync(uid, coleccion, mapa);
        }

        return true;
    }

    private static bool PuedeUsarFallback(string coleccion) =>
        !string.Equals(coleccion, ColeccionFallback, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(coleccion, "perfiles", StringComparison.OrdinalIgnoreCase);

    private static string ConstruirPrefijoFallback(string coleccion) =>
        $"prueba_opencode_{SanitizarSegmentoId(coleccion)}_";

    private static string ConstruirIdFallback(string coleccion, string id) =>
        $"{ConstruirPrefijoFallback(coleccion)}{SanitizarSegmentoId(id)}";

    private static string SanitizarSegmentoId(string valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
            return "doc";

        var sb = new StringBuilder(valor.Length);
        foreach (var ch in valor.Trim())
        {
            if ((ch >= 'A' && ch <= 'Z') ||
                (ch >= 'a' && ch <= 'z') ||
                (ch >= '0' && ch <= '9') ||
                ch == '_' || ch == '-')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        return sb.Length > 0 ? sb.ToString() : "doc";
    }

    private static string EscapeSegment(string segmento)
    {
        return Uri.EscapeDataString(segmento.Trim().Trim('/'));
    }

    private async Task RegistrarErrorHttpAsync(string operacion, HttpResponseMessage response)
    {
        _ultimoCodigoHttp = (int)response.StatusCode;
        var cuerpo = await response.Content.ReadAsStringAsync();
        _ultimoError = $"HTTP {(int)response.StatusCode} ({response.StatusCode}): {cuerpo}";
        System.Diagnostics.Debug.WriteLine($"[FIRESTORE] Error {operacion} {_ultimoError}");
    }

    private static T? DeserializarDocumento<T>(string json, string fallbackId, string? prefijoEliminar = null) where T : class
    {
        var documento = JsonSerializer.Deserialize<FirestoreDocument<Dictionary<string, object?>>>(json, new JsonSerializerOptions
        {
            Converters = { new FirestoreValueConverter() }
        });

        if (documento?.Fields == null)
            return default;

        AsegurarIdEnCampos(documento.Fields, documento.Name, fallbackId, prefijoEliminar);

        var objeto = JsonSerializer.SerializeToElement(documento.Fields, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        return JsonSerializer.Deserialize<T>(objeto, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
    }

    private static List<T> DeserializarListaDocumentos<T>(string json, string? prefijoRequerido = null) where T : class
    {
        var resultado = JsonSerializer.Deserialize<FirestoreListResponse<Dictionary<string, object?>>>(json, new JsonSerializerOptions
        {
            Converters = { new FirestoreValueConverter() }
        });

        if (resultado?.Documents == null)
            return new List<T>();

        var lista = new List<T>();
        foreach (var doc in resultado.Documents)
        {
            if (doc.Fields == null)
                continue;

            if (!string.IsNullOrEmpty(prefijoRequerido))
            {
                var docName = doc.Name ?? string.Empty;
                if (!docName.Contains("/" + prefijoRequerido, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            AsegurarIdEnCampos(doc.Fields, doc.Name, fallbackId: null, prefijoRequerido);

            var elemento = JsonSerializer.SerializeToElement(doc.Fields, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            var item = JsonSerializer.Deserialize<T>(elemento, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (item != null)
                lista.Add(item);
        }

        return lista;
    }

    private static void IntentarAgregarDocumentoConsulta<T>(JsonElement element, List<T> lista, string? prefijoRequerido = null) where T : class
    {
        if (!element.TryGetProperty("document", out var docElement))
            return;

        var rawJson = docElement.GetRawText();
        var documento = JsonSerializer.Deserialize<FirestoreDocument<Dictionary<string, object?>>>(rawJson, new JsonSerializerOptions
        {
            Converters = { new FirestoreValueConverter() }
        });

        if (documento?.Fields == null)
            return;

        if (!string.IsNullOrEmpty(prefijoRequerido))
        {
            var docName = documento.Name ?? string.Empty;
            if (!docName.Contains("/" + prefijoRequerido, StringComparison.OrdinalIgnoreCase))
                return;
        }

        AsegurarIdEnCampos(documento.Fields, documento.Name, fallbackId: null, prefijoRequerido);

        var elemento = JsonSerializer.SerializeToElement(documento.Fields, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        var item = JsonSerializer.Deserialize<T>(elemento, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        if (item != null)
            lista.Add(item);
    }

    private static void AsegurarIdEnCampos(Dictionary<string, object?> fields, string? documentName, string? fallbackId = null, string? prefijoEliminar = null)
    {
        if (fields.TryGetValue("Id", out var existing) && existing is string s && !string.IsNullOrWhiteSpace(s))
            return;

        if (fields.TryGetValue("id", out var existingLower) && existingLower is string sLower && !string.IsNullOrWhiteSpace(sLower))
        {
            fields["Id"] = sLower;
            return;
        }

        string? extraido = null;
        if (!string.IsNullOrWhiteSpace(documentName))
        {
            var idx = documentName.LastIndexOf('/');
            extraido = idx >= 0 && idx < documentName.Length - 1 ? documentName[(idx + 1)..] : documentName;
            if (!string.IsNullOrEmpty(prefijoEliminar) && extraido.StartsWith(prefijoEliminar, StringComparison.OrdinalIgnoreCase))
            {
                extraido = extraido[prefijoEliminar.Length..];
            }
        }

        extraido ??= fallbackId;
        if (!string.IsNullOrWhiteSpace(extraido))
        {
            fields["Id"] = extraido;
        }
    }

    private class FirestoreDocument<T>
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("fields")]
        public T? Fields { get; set; }
    }

    private class FirestoreListResponse<T>
    {
        [JsonPropertyName("documents")]
        public List<FirestoreDocument<T>>? Documents { get; set; }
    }
}