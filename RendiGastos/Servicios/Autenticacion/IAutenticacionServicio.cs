using RendiGastos.Modelos.Usuario;

namespace RendiGastos.Servicios.Autenticacion;

public interface IAutenticacionServicio
{
    Task<UsuarioLocal?> IniciarSesionAsync(string correo, string contrasena);
    Task<bool> RegistrarUsuarioAsync(Usuario usuario, string contrasena);
    Task<bool> RecuperarContrasenaAsync(string correo);
    Task<bool> CerrarSesionAsync();
    Task<UsuarioLocal?> RestaurarSesionAsync();
    Task<UsuarioLocal?> ObtenerPerfilAsync();
    Task<(bool exito, string mensaje)> ActualizarNombreAsync(string nombre);
    Task<(bool exito, string mensaje)> CambiarContrasenaAsync(string actual, string nueva);
    string? ObtenerUidActual();
}
