using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Auth.Api.Data;
using Auth.Api.Models;
using Google.Apis.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace Auth.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private const int MaxIntentos = 3;
    private const int MinutosBloqueo = 15;

    private readonly AppDbContext _context;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AuthController> _logger;
    private readonly PasswordHasher<Usuario> _hasher = new();

    public AuthController(
        AppDbContext context,
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<AuthController> logger)
    {
        _context = context;
        _config = config;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    [HttpPost("registro")]
    public async Task<IActionResult> Registro([FromBody] RegistroRequest request)
    {
        if (request.Password != request.ConfirmarPassword)
            return BadRequest(new { mensaje = "Las contraseñas no coinciden." });

        if (await _context.Usuarios.AnyAsync(u => u.Email == request.Email))
            return BadRequest(new { mensaje = "El correo electrónico ya está registrado." });

        if (await _context.Usuarios.AnyAsync(u => u.NombreUsuario == request.Usuario))
            return BadRequest(new { mensaje = "El nombre de usuario ya está registrado." });

        var nuevoUsuario = new Usuario
        {
            NombreUsuario = request.Usuario,
            Email = request.Email,
            Rol = "Cliente",
            Activo = false
        };
        nuevoUsuario.PasswordHash = _hasher.HashPassword(nuevoUsuario, request.Password);

        _context.Usuarios.Add(nuevoUsuario);
        await _context.SaveChangesAsync();

        try
        {
            var clientUsuarios = _httpClientFactory.CreateClient("UsuariosApi");
            clientUsuarios.DefaultRequestHeaders.Add("X-Internal-Api-Key", _config["InternalAuth:ApiKey"]);

            var respPerfil = await clientUsuarios.PostAsJsonAsync("api/Perfiles/interno", new
            {
                UsuarioId = nuevoUsuario.Id,
                Nombre = nuevoUsuario.NombreUsuario,
                Email = nuevoUsuario.Email
            });

            if (!respPerfil.IsSuccessStatusCode)
                return StatusCode(503, new { mensaje = "No se pudo crear el perfil en Usuarios.Api. Cuenta dejada pendiente." });
        }
        catch (TaskCanceledException)
        {
            return StatusCode(408, new { mensaje = "Timeout al comunicarse con Usuarios.Api. Cuenta dejada pendiente." });
        }
        catch (HttpRequestException)
        {
            return StatusCode(503, new { mensaje = "Usuarios.Api no está disponible. Cuenta dejada pendiente." });
        }

        nuevoUsuario.Activo = true;
        await _context.SaveChangesAsync();

        try
        {
            var clientNotif = _httpClientFactory.CreateClient("NotificacionesApi");
            clientNotif.DefaultRequestHeaders.Add("X-Internal-Api-Key", _config["InternalAuth:ApiKey"]);
            await clientNotif.PostAsJsonAsync("api/Notificaciones/enviar", new
            {
                UsuarioId = nuevoUsuario.Id,
                Destinatario = nuevoUsuario.Email,
                Tipo = "Bienvenida",
                Asunto = "Bienvenido al sistema",
                CuerpoHtml = $"<p>Hola <b>{nuevoUsuario.NombreUsuario}</b>, tu cuenta con rol Cliente fue registrada.</p>"
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning("No se pudo enviar correo de bienvenida: {Error}", ex.Message);
        }

        return Ok(new { mensaje = "Cuenta y perfil registrados correctamente.", usuarioId = nuevoUsuario.Id, rol = nuevoUsuario.Rol });
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        var usuario = await _context.Usuarios
            .FirstOrDefaultAsync(u => u.Email == request.Email || u.NombreUsuario == request.Email);

        if (usuario is null)
            return Unauthorized(new { mensaje = "Credenciales incorrectas." });

        if (!usuario.Activo)
            return StatusCode(StatusCodes.Status403Forbidden, new { mensaje = "La cuenta está deshabilitada o pendiente de activación." });

        if (usuario.BloqueadoHasta.HasValue && usuario.BloqueadoHasta > DateTime.UtcNow)
        {
            var min = Math.Ceiling((usuario.BloqueadoHasta.Value - DateTime.UtcNow).TotalMinutes);
            return StatusCode(StatusCodes.Status423Locked, new { mensaje = $"Cuenta bloqueada. Intenta en {min} minuto(s)." });
        }

        var verificacion = _hasher.VerifyHashedPassword(usuario, usuario.PasswordHash, request.Password);
        if (verificacion == PasswordVerificationResult.Failed)
        {
            usuario.IntentosFallidos++;
            if (usuario.IntentosFallidos >= MaxIntentos)
            {
                usuario.BloqueadoHasta = DateTime.UtcNow.AddMinutes(MinutosBloqueo);
                await _context.SaveChangesAsync();
                return StatusCode(StatusCodes.Status423Locked, new { mensaje = $"Cuenta bloqueada por {MinutosBloqueo} minutos." });
            }

            await _context.SaveChangesAsync();
            return Unauthorized(new { mensaje = $"Credenciales incorrectas. Te quedan {MaxIntentos - usuario.IntentosFallidos} intento(s)." });
        }

        usuario.IntentosFallidos = 0;
        usuario.BloqueadoHasta = null;
        await _context.SaveChangesAsync();

        return Ok(new { token = GenerarJwt(usuario) });
    }

    [HttpPost("google")]
    public async Task<IActionResult> LoginConGoogle([FromBody] GoogleLoginRequest request)
    {
        var clientId = _config["Google:ClientId"];
        if (string.IsNullOrWhiteSpace(clientId))
            return StatusCode(500, new { mensaje = "Google ClientId no configurado." });

        GoogleJsonWebSignature.Payload payload;
        try
        {
            payload = await GoogleJsonWebSignature.ValidateAsync(request.IdToken, new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = new[] { clientId }
            });
        }
        catch (InvalidJwtException)
        {
            return Unauthorized(new { mensaje = "Token de Google inválido o expirado." });
        }

        if (!payload.EmailVerified)
            return Unauthorized(new { mensaje = "El correo de la cuenta de Google no está verificado." });

        var usuario = await _context.Usuarios.FirstOrDefaultAsync(u => u.GoogleSub == payload.Subject);

        if (usuario is null)
        {
            if (await _context.Usuarios.AnyAsync(u => u.Email == payload.Email))
                return Conflict(new { mensaje = "Ya existe una cuenta local con ese correo. Inicia sesión con tu contraseña." });

            usuario = new Usuario
            {
                NombreUsuario = payload.Name ?? payload.Email.Split('@')[0],
                Email = payload.Email,
                GoogleSub = payload.Subject,
                Rol = "Cliente",
                Activo = false,
                PasswordHash = _hasher.HashPassword(new Usuario(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))
            };

            _context.Usuarios.Add(usuario);
            await _context.SaveChangesAsync();

            try
            {
                var clientUsuarios = _httpClientFactory.CreateClient("UsuariosApi");
                clientUsuarios.DefaultRequestHeaders.Add("X-Internal-Api-Key", _config["InternalAuth:ApiKey"]);
                var respPerfil = await clientUsuarios.PostAsJsonAsync("api/Perfiles/interno", new
                {
                    UsuarioId = usuario.Id,
                    Nombre = usuario.NombreUsuario,
                    Email = usuario.Email
                });

                if (!respPerfil.IsSuccessStatusCode)
                    return StatusCode(503, new { mensaje = "No se pudo crear el perfil en Usuarios.Api." });
            }
            catch (Exception)
            {
                return StatusCode(503, new { mensaje = "Usuarios.Api no disponible para crear el perfil." });
            }

            usuario.Activo = true;
            await _context.SaveChangesAsync();
        }

        if (!usuario.Activo)
            return StatusCode(StatusCodes.Status403Forbidden, new { mensaje = "La cuenta está deshabilitada." });

        return Ok(new { token = GenerarJwt(usuario) });
    }

    [HttpPost("olvide-password")]
    public async Task<IActionResult> OlvidePassword([FromBody] OlvidePasswordRequest request)
    {
        const string respuestaGenerica = "Si el correo está registrado, recibirás un enlace para restablecer tu contraseña.";
        var usuario = await _context.Usuarios.FirstOrDefaultAsync(u => u.Email == request.Email);

        if (usuario is null)
            return Ok(new { mensaje = respuestaGenerica });

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        usuario.TokenRecuperacion = token;
        usuario.TokenExpiracion = DateTime.UtcNow.AddMinutes(15);
        await _context.SaveChangesAsync();

        var enlace = $"{Request.Scheme}://{Request.Host}/restablecer.html?email={Uri.EscapeDataString(usuario.Email)}&token={token}";

        try
        {
            var clientNotif = _httpClientFactory.CreateClient("NotificacionesApi");
            clientNotif.DefaultRequestHeaders.Add("X-Internal-Api-Key", _config["InternalAuth:ApiKey"]);

            var resp = await clientNotif.PostAsJsonAsync("api/Notificaciones/enviar", new
            {
                UsuarioId = usuario.Id,
                Destinatario = usuario.Email,
                Tipo = "Recuperacion",
                Asunto = "Recuperación de contraseña",
                CuerpoHtml = $"<p>Usa este enlace (válido por 15 minutos):</p><p><a href='{enlace}'>Restablecer contraseña</a></p><p>Token: <b>{token}</b></p>"
            });

            if (!resp.IsSuccessStatusCode)
                return StatusCode(503, new { mensaje = "No se pudo procesar la solicitud de notificación en este momento." });
        }
        catch (TaskCanceledException)
        {
            return StatusCode(408, new { mensaje = "Tiempo de espera agotado al contactar el servicio de notificaciones." });
        }
        catch (HttpRequestException)
        {
            return StatusCode(503, new { mensaje = "Servicio de notificaciones no disponible." });
        }

        return Ok(new { mensaje = respuestaGenerica });
    }

    [HttpPost("restablecer-password")]
    public async Task<IActionResult> RestablecerPassword([FromBody] RestablecerPasswordRequest request)
    {
        var usuario = await _context.Usuarios.FirstOrDefaultAsync(u => u.Email == request.Email);
        if (usuario is null || string.IsNullOrEmpty(usuario.TokenRecuperacion) || usuario.TokenRecuperacion != request.Token)
            return BadRequest(new { mensaje = "El enlace o token de recuperación es inválido." });

        if (!usuario.TokenExpiracion.HasValue || usuario.TokenExpiracion < DateTime.UtcNow)
            return BadRequest(new { mensaje = "El token de recuperación ha expirado." });

        usuario.PasswordHash = _hasher.HashPassword(usuario, request.NuevaPassword);
        usuario.TokenRecuperacion = null;
        usuario.TokenExpiracion = null;
        usuario.IntentosFallidos = 0;
        usuario.BloqueadoHasta = null;

        await _context.SaveChangesAsync();
        return Ok(new { mensaje = "Contraseña actualizada correctamente." });
    }

    [Authorize]
    [HttpPost("cambiar-password")]
    public async Task<IActionResult> CambiarPassword([FromBody] CambiarPasswordRequest request)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var usuarioId))
            return Unauthorized();

        var usuario = await _context.Usuarios.FindAsync(usuarioId);
        if (usuario is null) return Unauthorized();

        var verificacion = _hasher.VerifyHashedPassword(usuario, usuario.PasswordHash, request.PasswordActual);
        if (verificacion == PasswordVerificationResult.Failed)
            return BadRequest(new { mensaje = "La contraseña actual es incorrecta." });

        usuario.PasswordHash = _hasher.HashPassword(usuario, request.NuevaPassword);
        await _context.SaveChangesAsync();
        return Ok(new { mensaje = "Contraseña cambiada correctamente." });
    }

    [Authorize(Roles = "Administrador")]
    [HttpGet("admin/usuarios")]
    public async Task<IActionResult> ListarUsuarios()
    {
        var lista = await _context.Usuarios
            .Select(u => new { u.Id, u.NombreUsuario, u.Email, u.Rol, u.Activo, u.IntentosFallidos, u.BloqueadoHasta })
            .ToListAsync();
        return Ok(lista);
    }

    [Authorize(Roles = "Administrador")]
    [HttpPut("admin/usuarios/{id:int}/rol")]
    public async Task<IActionResult> CambiarRol(int id, [FromBody] CambiarRolRequest request)
    {
        if (request.Rol != "Cliente" && request.Rol != "Administrador")
            return BadRequest(new { mensaje = "Rol inválido. Usa 'Cliente' o 'Administrador'." });

        var usuario = await _context.Usuarios.FindAsync(id);
        if (usuario is null) return NotFound();

        if (usuario.Rol == "Administrador" && request.Rol != "Administrador" && usuario.Activo)
        {
            var adminsActivos = await _context.Usuarios.CountAsync(u => u.Rol == "Administrador" && u.Activo);
            if (adminsActivos <= 1)
                return BadRequest(new { mensaje = "No puedes quitar el rol al último Administrador activo." });
        }

        usuario.Rol = request.Rol;
        await _context.SaveChangesAsync();
        return Ok(new { mensaje = "Rol actualizado.", usuario.Id, usuario.Rol });
    }

    [Authorize(Roles = "Administrador")]
    [HttpPut("admin/usuarios/{id:int}/estado")]
    public async Task<IActionResult> CambiarEstado(int id, [FromBody] CambiarEstadoRequest request)
    {
        var usuario = await _context.Usuarios.FindAsync(id);
        if (usuario is null) return NotFound();

        if (usuario.Rol == "Administrador" && usuario.Activo && !request.Activo)
        {
            var adminsActivos = await _context.Usuarios.CountAsync(u => u.Rol == "Administrador" && u.Activo);
            if (adminsActivos <= 1)
                return BadRequest(new { mensaje = "No puedes deshabilitar al último Administrador activo." });
        }

        usuario.Activo = request.Activo;
        await _context.SaveChangesAsync();
        return Ok(new { mensaje = "Estado actualizado.", usuario.Id, usuario.Activo });
    }

    private string GenerarJwt(Usuario usuario)
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, usuario.Id.ToString()),
            new Claim(ClaimTypes.Name, usuario.NombreUsuario),
            new Claim(ClaimTypes.Email, usuario.Email),
            new Claim(ClaimTypes.Role, usuario.Rol)
        };

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_config["Jwt:Key"]!));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _config["Jwt:Issuer"],
            audience: _config["Jwt:Audience"],
            claims: claims,
            expires: DateTime.UtcNow.AddHours(2),
            signingCredentials: creds
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

public record RegistroRequest(string Usuario, string Email, string Password, string ConfirmarPassword);
public record LoginRequest(string Email, string Password);
public record GoogleLoginRequest(string IdToken);
public record OlvidePasswordRequest(string Email);
public record RestablecerPasswordRequest(string Email, string Token, string NuevaPassword);
public record CambiarPasswordRequest(string PasswordActual, string NuevaPassword);
public record CambiarRolRequest(string Rol);
public record CambiarEstadoRequest(bool Activo);