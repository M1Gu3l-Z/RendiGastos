using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;
using RendiGastos.Servicios.Autenticacion;

namespace RendiGastos.Scanit.Servicios;

public sealed class OcrLayoutCache : IOcrLayoutCache
{
    private readonly object _sync = new();
    private OcrResult? _lastResult;
    private string? _uidPropietario;
    private long _generacionSesionPropietario;

    public void Set(OcrResult result)
    {
        if (result is null)
        {
            return;
        }

        lock (_sync)
        {
            var auth = ObtenerAutenticacionActiva();
            if (auth is null)
            {
                LimpiarBloqueado();
                return;
            }

            var (generacion, uid) = auth.ObtenerInstantaneaSesion();
            if (!auth.EsSesionVigente(generacion, uid))
            {
                LimpiarBloqueado();
                return;
            }

            _lastResult = result;
            _uidPropietario = uid;
            _generacionSesionPropietario = generacion;
        }
    }

    public bool TrySetIfSessionCurrent(OcrResult result, long expectedSessionGeneration)
    {
        if (result is null || expectedSessionGeneration <= 0)
        {
            return false;
        }

        lock (_sync)
        {
            var auth = ObtenerAutenticacionActiva();
            if (auth is null)
            {
                return false;
            }

            var (generacion, uid) = auth.ObtenerInstantaneaSesion();
            if (generacion != expectedSessionGeneration || !auth.EsSesionVigente(generacion, uid))
            {
                return false;
            }

            _lastResult = result;
            _uidPropietario = uid;
            _generacionSesionPropietario = generacion;
            return true;
        }
    }

    public bool TrySetIfSessionCurrent(OcrResult result, long expectedSessionGeneration, string expectedUid)
    {
        if (result is null || expectedSessionGeneration <= 0 || string.IsNullOrWhiteSpace(expectedUid))
        {
            return false;
        }

        lock (_sync)
        {
            var auth = ObtenerAutenticacionActiva();
            if (auth is null || !auth.EsSesionVigente(expectedSessionGeneration, expectedUid))
            {
                return false;
            }

            _lastResult = result;
            _uidPropietario = expectedUid;
            _generacionSesionPropietario = expectedSessionGeneration;
            return true;
        }
    }

    public bool TryGet(out OcrResult result)
    {
        lock (_sync)
        {
            if (_lastResult is null)
            {
                result = null!;
                return false;
            }

            var auth = ObtenerAutenticacionActiva();
            if (auth is null || !auth.EsSesionVigente(_generacionSesionPropietario, _uidPropietario))
            {
                LimpiarBloqueado();
                result = null!;
                return false;
            }

            result = _lastResult;
            return true;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            LimpiarBloqueado();
        }
    }

    private void LimpiarBloqueado()
    {
        _lastResult = null;
        _uidPropietario = null;
        _generacionSesionPropietario = 0;
    }

    private static AutenticacionServicio? ObtenerAutenticacionActiva()
    {
        return IPlatformApplication.Current?.Services?.GetService<IAutenticacionServicio>() as AutenticacionServicio
               ?? AutenticacionServicio.InstanciaActiva;
    }
}
