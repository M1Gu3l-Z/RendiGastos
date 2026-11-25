namespace RendiGastos.Navegacion;

public static class Rutas
{
    // Identificadores de página / registro
    public const string Login = "Login";
    public const string Registro = "Registro";
    public const string RecuperarPassword = "RecuperarPassword";
    public const string Inicio = "Inicio";
    public const string Scanit = "Scanit";

    // Rutas absolutas para navegación directa (limpiando stack)
    public const string RutaLogin = "//Login";
    public const string RutaInicio = "//Inicio";
    public const string RutaGastos = "//Gastos";
    public const string RutaScanit = "//Scanit";
    public const string RutaRendiciones = "//Rendiciones";

    // Rutas absolutas para navegación directa a RENDICIONES
    public const string Rendiciones = "Rendiciones";
    public const string CrearRendicion = "CrearRendicion";
    public const string DetalleRendicion = "DetalleRendicion";

    // Rutas de GASTOS
    public const string Gastos = "Gastos";
    public const string CrearGasto = "CrearGasto";
    public const string DetalleGasto = "DetalleGasto";

    // Rutas de CONFIGURACIÓN Y ACERCA DE (menú lateral, sin pestaña en TabBar)
    public const string Configuracion = "Configuracion";
    public const string AcercaDeRendiGastos = "AcercaDeRendiGastos";
}
