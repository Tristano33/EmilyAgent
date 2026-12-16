# Emily

Agente de escritorio para desarrollar, refactorizar y sanitizar proyectos **Laravel** con **Inertia + Vue** o **Livewire**.

Emily es una aplicación de escritorio hecha con Avalonia (.NET 10). Se conecta a cualquier proveedor compatible con la API de OpenAI y trabaja sobre una carpeta real de proyecto.

## Funciones

- **Tres modos de trabajo:** Desarrollo, Refactor y Sanitización.
- **Chat con streaming** y visualización de las llamadas a herramientas (argumentos, estado y resultado).
- **Herramientas locales:**
  - `listar_archivos`, `buscar_patron`, `leer_archivo`
  - `proponer_cambio` y `proponer_cambios` (propuestas pendientes de aprobación, con diff y backup)
  - `ejecutar_comando` (Laravel artisan, composer, npm, Pint, PHPStan, git de solo lectura, rg)
  - `ejecutar_verificacion` (Pint, PHPStan, artisan test, scripts npm y npm audit)
  - `analizar_seguridad` (riesgos OWASP)
- **Servidores MCP:** gestión de servidores stdio, HTTP y SSE desde Ajustes o `mcp.json`, con aprobación por herramienta.
- **Revisión de cambios:** diff línea a línea, aplicar, descartar y revertir con verificación de integridad SHA-256.
- **Sesiones largas:** journal por sesión y compactación automática con checkpoints y resumen incremental.
- **Interfaz responsive** que adapta barras, paneles y modales al ancho de la ventana.

## Requisitos

- [.NET 10 SDK](https://dotnet.microsoft.com/) y escritorio con soporte para Avalonia (Windows, Linux o macOS).
- Opcional, para las herramientas del proyecto:
  - `php` y `composer` (Laravel, Pint y PHPStan),
  - `node` y `npm` (scripts de frontend),
  - `rg` (ripgrep) para búsquedas rápidas.

## Compilar y ejecutar

```bash
cd Emily
dotnet build Emily.csproj
dotnet run --project Emily.csproj
```

Si usas la solución:

```bash
dotnet build Practica.slnx
```

## Configuración

En Ajustes (⚙) de la app puedes configurar:

| Campo | Variable de entorno | Ejemplo |
| --- | --- | --- |
| URL base | `OPENAI_BASE_URL` | `https://api.openai.com/v1` |
| Modelo | `OPENAI_MODEL` | `gpt-5-codex` |
| API key | `OPENAI_API_KEY` | `sk-...` |

Los hosts locales (`localhost`, `127.0.0.1`, `::1`, `0.0.0.0`) como Ollama o LM Studio no necesitan API key.

Los datos locales se guardan en la carpeta de configuración de la app (`~/.config/Emily/` en Linux):

- `settings.json`: proveedor y ajustes.
- `mcp.json`: servidores MCP.
- `projects.json`: proyectos abiertos.
- `projects/<id>/`: sesiones, journals, cambios propuestos, estado y copias de seguridad.

## Estructura del proyecto

```
Emily/
├── Assets/       # Iconos y recursos
├── Controls/     # Controles propios (MarkdownView)
├── Models/       # Modelos de datos
├── Services/     # Agente, herramientas, MCP, cambios, verificaciones, sesiones, etc.
├── Styles/       # Tema y estilos
├── ViewModels/   # Lógica de presentación (MVVM)
├── Views/        # Ventanas y paneles Avalonia
├── App.axaml(.cs)
└── Program.cs
```

## Documentación

- [`docs/PLAN.md`](docs/PLAN.md): plan del proyecto, fases y estado funcional.
- [`docs/PENDIENTES_AGENTE.md`](docs/PENDIENTES_AGENTE.md): qué le falta al agente para programar, refactorizar y sanitizar proyectos en Laravel.
