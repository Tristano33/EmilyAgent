# Emily

Agente de escritorio para desarrollar, refactorizar y sanitizar proyectos **Laravel** con **Inertia + Vue** o **Livewire**.

Emily es una aplicación de escritorio hecha con Avalonia (.NET 10). Se conecta a cualquier proveedor compatible con la API de OpenAI y trabaja sobre una carpeta real de proyecto.

## Funciones

- **Tres modos de trabajo:** Desarrollo, Refactor y Sanitización.
- **Chat con streaming** y visualización de las llamadas a herramientas (argumentos, estado y resultado).
- **Herramientas locales:**
  - `mapa_proyecto`, `listar_archivos`, `buscar_patron`, `leer_archivo` (con rango de líneas)
  - `proponer_cambio`, `proponer_cambios`, `editar_archivo`, `borrar_archivo` y `mover_archivo` (propuestas pendientes de aprobación, con diff, backup y validación `php -l` en archivos PHP)
  - `ejecutar_comando` (Laravel artisan, `php -l`, composer incluido `audit`, npm, Pint, PHPStan, git de solo lectura, rg)
  - `ejecutar_verificacion` (Pint, PHPStan, artisan test, scripts npm, npm audit y composer audit)
  - `analizar_seguridad` (riesgos OWASP con fragmento de código y corrección recomendada)
- **Verificación automática:** al aplicar o revertir cambios se ejecutan las verificaciones y el análisis de seguridad.
- **Servidores MCP:** gestión de servidores stdio, HTTP y SSE desde Ajustes o `mcp.json`, con aprobación por herramienta.
- **Revisión de cambios:** diff línea a línea, aplicar, descartar y revertir (por archivo o en lote) con verificación de integridad SHA-256.
- **Contexto y caché por sesión:** cada sesión tiene su propia caché de adjuntos y de cambios propuestos, y el agente recibe sus archivos, cambios y memoria compactada en el prompt.
- **Dashboard por proyecto:** ventana con el resumen del proyecto, todos los cambios de sus sesiones, los contextos inyectados (base y por sesión) y una vista de seguridad con análisis y hallazgos.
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

## Publicar para Windows (sin .NET instalado)

```bash
dotnet publish Emily/Emily.csproj -p:PublishProfile=win-x64 --source https://api.nuget.org/v3/index.json
```

El resultado queda en `artifacts/publish/win-x64/` (`Emily.exe` + runtime incluido). Para generar un ZIP portable:

```powershell
Compress-Archive -Path "artifacts/publish/win-x64/*" -DestinationPath "artifacts/release/Emily-0.1.0-win-x64.zip" -Force
```

No hace falta tener .NET instalado en la máquina de destino. La primera versión se distribuye como ZIP portable; falta instalador y firma del ejecutable.

## Recuperar sesiones dañadas

Al abrir un proyecto, Emily revisa `sessions.cache.json`, su copia `.bak.json` y los journals de cada sesión. Si una caché está corrupta se usa la copia de seguridad; si faltan sesiones se reconstruyen desde su journal; las líneas truncadas se quitan tras guardar una copia `.corrupt.bak`. Las sesiones afectadas muestran ⚠ y el botón «⚠ Reparar sesiones dañadas» en la barra lateral vuelve a lanzar la reparación. El resto de sesiones sigue funcionando.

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
- `projects/<id>/`: sesiones, journals, estado y copias de seguridad.
  - `sessions/<sessionId>/changes.json`: cambios propuestos de cada sesión, con sus backups en `backups/`.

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
