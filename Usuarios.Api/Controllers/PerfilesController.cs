using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Usuarios.Api.Data;
using Usuarios.Api.Models;

namespace Usuarios.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PerfilesController : ControllerBase
{
    private readonly UsuariosDbContext _context;
    private readonly IConfiguration _config;

    public PerfilesController(UsuariosDbContext context, IConfiguration config)
    {
        _context = context;
        _config = config;
    }

    // Endpoint interno llamado por Auth.Api al registrar un usuario
    [HttpPost("interno")]
    public async Task<IActionResult> CrearPerfilInterno([FromBody] CrearPerfilRequest request)
    {
        var apiKeyEsperada = _config["InternalAuth:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKeyEsperada) ||
            !Request.Headers.TryGetValue("X-Internal-Api-Key", out var apiKeyRecibida) ||
            apiKeyRecibida != apiKeyEsperada)
        {
            return Unauthorized(new { mensaje = "Acceso interno no autorizado." });
        }

        if (await _context.Perfiles.AnyAsync(p => p.UsuarioId == request.UsuarioId))
            return Ok(new { mensaje = "El perfil ya existía." });

        var perfil = new Perfil
        {
            UsuarioId = request.UsuarioId,
            Nombre = request.Nombre,
            Email = request.Email
        };

        _context.Perfiles.Add(perfil);
        await _context.SaveChangesAsync();

        return CreatedAtAction(nameof(ObtenerPorUsuarioId), new { usuarioId = perfil.UsuarioId }, perfil);
    }

    [Authorize]
    [HttpGet("mio")]
    public async Task<IActionResult> MiPerfil()
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var usuarioId))
            return Unauthorized();

        var perfil = await _context.Perfiles.FirstOrDefaultAsync(p => p.UsuarioId == usuarioId);
        return perfil is null ? NotFound(new { mensaje = "Perfil no encontrado." }) : Ok(perfil);
    }

    [Authorize]
    [HttpPut("mio")]
    public async Task<IActionResult> ActualizarMiPerfil([FromBody] ActualizarPerfilRequest request)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var usuarioId))
            return Unauthorized();

        var perfil = await _context.Perfiles.FirstOrDefaultAsync(p => p.UsuarioId == usuarioId);
        if (perfil is null)
            return NotFound(new { mensaje = "Perfil no encontrado." });

        perfil.Nombre = request.Nombre;
        perfil.Telefono = request.Telefono;
        perfil.Direccion = request.Direccion;
        perfil.FechaActualizacionUtc = DateTime.UtcNow;

        await _context.SaveChangesAsync();
        return Ok(perfil);
    }

    // Valida propiedad del recurso: solo el dueño o un Administrador pueden verlo (403 si es ajeno)
    [Authorize]
    [HttpGet("{usuarioId:int}")]
    public async Task<IActionResult> ObtenerPorUsuarioId(int usuarioId)
    {
        var idActual = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var esAdmin = User.IsInRole("Administrador");

        if (!esAdmin && idActual != usuarioId.ToString())
            return Forbid(); // Devuelve HTTP 403

        var perfil = await _context.Perfiles.FirstOrDefaultAsync(p => p.UsuarioId == usuarioId);
        return perfil is null ? NotFound(new { mensaje = "Perfil no encontrado." }) : Ok(perfil);
    }

    [Authorize(Roles = "Administrador")]
    [HttpGet]
    public async Task<IActionResult> ListarTodos()
    {
        return Ok(await _context.Perfiles.ToListAsync());
    }
}

public record CrearPerfilRequest(int UsuarioId, string Nombre, string Email);
public record ActualizarPerfilRequest(string Nombre, string? Telefono, string? Direccion);