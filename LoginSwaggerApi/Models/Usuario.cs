namespace Auth.Api.Models;

public class Usuario
{
    public int Id { get; set; }
    public string NombreUsuario { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string Rol { get; set; } = "Cliente"; // "Cliente" o "Administrador"
    public bool Activo { get; set; } = true;
    public string? GoogleSub { get; set; } // Identificador único de Google (sub)

    public int IntentosFallidos { get; set; } = 0;
    public DateTime? BloqueadoHasta { get; set; }

    public string? TokenRecuperacion { get; set; }
    public DateTime? TokenExpiracion { get; set; }
}