# Plan de Emily — Agente Laravel (Inertia Vue + Livewire)

## 1. Propósito

Agente de escritorio (Avalonia + .NET 10) especializado en proyectos **Laravel con Inertia + Vue y Livewire**, con tres modos de trabajo:

- **Desarrollo:** features, controladores, Form Requests, componentes Vue/Inertia, componentes y acciones Livewire, migraciones y tests.
- **Refactor:** clean code, separación de responsabilidades, patrones, eliminación de duplicación y cobertura de tests.
- **Sanitización:** auditoría y corrección de riesgos OWASP (XSS, SQLi, mass assignment, CSRF, validación de entrada, exposición de datos en props de Inertia, etc.).

El agente usa **Microsoft Agent Framework** (`Microsoft.Agents.AI` + `Microsoft.Agents.AI.OpenAI`) con un cliente OpenAI-compatible (OpenAI, OpenRouter, Groq, Ollama, LM Studio) y herramientas vía **MCP** (`ModelContextProtocol`).

## 2. UI (bosquejo actual — `Emily/Views/MainWindow.axaml`)

- Barra superior: marca, proyecto activo, estado MCP, modelo y ajustes.
- Sidebar izquierdo: modos del agente, stack del proyecto, botón **«＋ Abrir proyecto»** y **proyectos con sus sesiones agrupadas**.
  - El proyecto activo se muestra expandido con sus sesiones y acción "Nueva sesión en <proyecto>".
  - Los demás proyectos aparecen colapsados con el número de sesiones y la fecha de la última.
  - Arranque vacío: sin proyectos, sesiones, adjuntos ni archivos clave predefinidos; los estados vacíos guían a abrir una carpeta real.
- Centro: hilo de conversación con streaming, bloque de herramientas ejecutadas por mensaje (nombre, argumentos, estado y resultado), hallazgos de seguridad con severidad, diff propuesto y acciones; composer con chips de contexto.
- Panel derecho: pestañas Contexto / Cambios / Seguridad, ficha del proyecto, herramientas locales y MCP dinámicas, verificaciones reales (Pint, PHPStan, artisan test, scripts npm y npm audit), cambios propuestos con Diff/Aplicar/Descartar/Revertir y archivos en contexto.
- Modal de ajustes del proveedor con gestor MCP (lista de servidores con estado, activar/desactivar, editar/eliminar, editor para transporte stdio/HTTP/SSE con cabeceras, `autoApprove` y recarga) y ruta de `mcp.json`; modal de confirmación para herramientas MCP sin `autoApprove`; modal de diff para revisar cambios antes de aprobarlos.
- Barra de estado: rama, versiones, estado MCP, ruta de la caché de estado del proyecto activo, consumo de tokens de la sesión y versión.
- Aviso de presupuesto de tokens en el composer (al 80 % y al agotarse) y campo «Presupuesto de tokens por sesión» en Ajustes.

## 2.1 Estructura modular del proyecto

```
Emily/
├── Models/                  # Datos puros (sin UI): AgentMode, Project, Session, ProjectStateCache,
│                            # ChangeProposal, McpConfig, McpToolInfo, SecurityFinding, VerificationCheck…
├── Services/
│   ├── IWorkspaceService.cs / WorkspaceService.cs   # proyectos reales, sesiones, caché de estado
│   ├── Agent/               # OpenAiCompatibleAgentService, PromptBuilder, eventos de streaming/tools
│   ├── Changes/             # IChangeProposalService, JsonChangeProposalService, LineDiff
│   ├── Mcp/                 # IMcpService, McpClientService (stdio/HTTP/SSE, mcp.json), McpToolWrappers (prefijo + aprobación)
│   ├── Platform/            # PathResolver, AvaloniaFolderPickerService
│   ├── Processes/           # ProcessRunner (timeout, sin claves API en el entorno)
│   ├── Projects/            # ProjectScanner, JsonProjectRegistry (projects.json)
│   ├── Security/            # ISecurityScanner, SecurityScanner (OWASP heurístico + caché)
│   ├── Settings/            # JsonAppSettingsService (settings.json)
│   ├── Storage/             # JsonSessionStore, JsonProjectStateStore
│   ├── Tools/               # IProjectToolService, ProjectToolFactory (AIFunction locales)
│   └── Verification/        # IVerificationService, VerificationService
├── ViewModels/
│   ├── MainViewModel.cs         # Orquestador: selección activa, pestañas, comandos globales
│   ├── AgentModeViewModel.cs    # Tarjeta de modo + comando seleccionar
│   ├── ProjectViewModel.cs      # Proyecto: expandir/colapsar, sesiones, nueva sesión
│   ├── SessionViewModel.cs      # Sesión: título, modo, estado de selección
│   ├── ChatMessageViewModel.cs  # Mensaje + tool calls
│   ├── ToolCallViewModel.cs     # Llamada a herramienta (ejecutando/listo/error)
│   ├── ChangeProposalViewModel.cs # Propuesta con Diff/Aplicar/Descartar/Revertir
│   └── McpServerViewModel.cs    # Servidor MCP en Ajustes: estado, activar/editar/eliminar
├── Views/                   # Un UserControl por zona de la ventana
│   ├── MainWindow.axaml         # Composición del layout + modales de ajustes y diff
│   ├── TopBarView.axaml
│   ├── SidebarView.axaml        # Modos + abrir proyecto + proyectos/sesiones
│   ├── ChatPanelView.axaml      # Hilo + bloque de herramientas + estados vacíos
│   ├── ContextPanelView.axaml   # Pestañas Contexto / Cambios / Seguridad
│   └── StatusBarView.axaml
├── Styles/EmilyTheme.axaml  # Estilos y ControlTheme centralizados (BareButton, cards, chips…)
├── App.axaml(.cs)           # Composición de dependencias reales (servicios → MainViewModel)
└── Program.cs
```

Regla: las Views solo bindean propiedades/comandos; la lógica de selección vive en `MainViewModel`; no hay datos semilla ni mocks: todo proyecto, herramienta, verificación, cambio y hallazgo proviene del disco o de la caché del proyecto.

## 3. Persistencia de sesiones y estado de proyectos mediante archivo caché

### 3.1 Problema

Las sesiones largas acumulan mensajes, salidas de herramientas y diffs; el contexto puede crecer hasta superar la ventana del modelo o corromperse (JSON truncado, escrituras parciales, referencias a archivos obsoletos, resúmenes inconsistentes). Además, se necesita manejar **varias sesiones por proyecto** sin que una sesión dañada afecte a las demás.

### 3.2 Propuesta

Un **archivo caché por proyecto** como índice y almacén de trabajo de las sesiones. En la implementación actual se guarda en la configuración de la app (`~/.config/Emily/` en Linux), separado por `projectId`:

```
~/.config/Emily/
├── settings.json                          # proveedor OpenAI-compatible (URL base, modelo, API key)
├── mcp.json                               # servidores MCP stdio/HTTP/SSE (command/args/env/url/headers/enabled/autoApprove, {projectPath})
├── projects.json                          # registro de proyectos abiertos por el usuario
└── projects/
    └── <projectId>/
        ├── sessions.cache.json            # índice de sesiones por proyecto
        ├── sessions.cache.bak.json        # copia de seguridad rotativa (última versión válida)
        ├── journal/
        │   └── <session-id>.jsonl         # registro append-only por sesión (fuente de verdad recuperable)
        ├── state.cache.json               # estado del proyecto: snapshot, sesión/pestaña activa, verificaciones y seguridad
        ├── state.cache.bak.json           # copia de seguridad del estado del proyecto
        └── sessions/
            └── <session-id>/
                ├── changes.json           # propuestas de cambio propias de la sesión
                ├── changes.bak.json       # copia de seguridad de las propuestas
                └── backups/
                    └── <changeId>_<archivo>.bak   # copia del archivo original para revertir cambios aplicados
```

- `sessions.cache.json` es **derivado y reconstruible** desde los journals; se puede borrar sin perder sesiones.
- Cada sesión vive aislada en su propio journal, así una sesión corrupta no invalida el resto.
- La caché global (`projects.json`) solo guarda la lista de proyectos abiertos y sus rutas; las sesiones y el estado pertenecen al proyecto.
- `state.cache.json` persiste por proyecto: nombre/ruta/stack/Info escaneados, `lastOpenedAt`, `activeSessionId`, `activeInspectionTab`, `verifications`, `securityFindings`, `hasSecurityScan`, `refactorBaseline` (línea base de Refactor por proyecto), `projectMemory` (memoria compartida entre sesiones) y `sessionTokensUsed` (tokens por sesión). Al arrancar se restaura el último proyecto abierto, su sesión activa y su pestaña de inspección; si la carpeta del proyecto no está disponible, se conserva el proyecto con el último snapshot cacheado.
- `changes.json` + `backups/`: los cambios propuestos por el agente no se escriben hasta que el usuario los aprueba; cada aplicación guarda backup y verifica el hash SHA-256 del archivo para detectar modificaciones externas antes de aplicar o revertir.

### 3.3 Esquema tentativo de `sessions.cache.json`

```json
{
  "schemaVersion": 1,
  "projectId": "tienda-laravel",
  "projectPath": "/home/usuario/Proyectos/tienda-laravel",
  "updatedAt": "2026-12-15T20:30:00Z",
  "activeSessionId": "ses_012",
  "sessions": [
    {
      "id": "ses_012",
      "title": "Auditar checkout y sanitizar validaciones",
      "mode": "sanitization+refactor",
      "status": "active",
      "createdAt": "2026-12-15T18:00:00Z",
      "updatedAt": "2026-12-15T20:29:00Z",
      "journalFile": "journal/ses_012.jsonl",
      "turnCount": 14,
      "messageCount": 63,
      "checkpoint": {
        "turn": 12,
        "summary": "Resumen compacto de decisiones, archivos tocados y pendientes.",
        "touchedFiles": ["app/Http/Controllers/CheckoutController.php"],
        "lastMessageOffset": 58,
        "sha256": "..."
      },
      "model": "gpt-5-codex",
      "usage": { "inputTokens": 0, "outputTokens": 0 }
    }
  ]
}
```

### 3.4 Estrategias contra corrupción y sesiones largas

1. **Escritura atómica:** escribir en `sessions.cache.json.tmp`, `Flush(true)` y luego `File.Move(..., overwrite: true)`; conservar la versión anterior como `.bak.json`.
2. **Journal append-only por sesión:** cada turno (mensaje usuario, respuesta, tool call/result, diff aplicado) se añade a `journal/<id>.jsonl`; la caché solo guarda índice + checkpoints.
3. **Checkpoints y compactación:** cada N turnos (p. ej. 10) o al superar un umbral de tokens, generar un resumen estructurado (decisiones, archivos modificados, tareas pendientes, hallazgos) y guardarlo como checkpoint. El contexto activo = último checkpoint + cola de mensajes recientes.
4. **Límite de contexto:** presupuesto de tokens por sesión; truncar/elidir salidas largas de herramientas guardando la salida completa en disco y una referencia en el journal.
5. **Integridad:** `schemaVersion`, checksum SHA-256 por checkpoint y validación al cargar. Si la caché falla, reconstruir desde los journals e ignorar líneas corruptas (tolerancia a la última línea truncada).
6. **Recuperación:** modo "recuperar sesión" que repara la caché, restaura desde `.bak` o reconstruye desde journals; las sesiones dañadas se marcan como `corrupted` sin bloquear las demás.
7. **Cierre limpio:** al cerrar la app o cambiar de proyecto, forzar checkpoint y flush; bloqueo de archivo por sesión para evitar escrituras concurrentes.
8. **Privacidad/seguridad:** las sesiones pueden contener rutas y código del proyecto; se guardan dentro del proyecto y se añade `.emily/` a `.gitignore` automáticamente.

### 3.5 Plan por fases

- **Fase 0 (completada):** bosquejo UI y definición de arquitectura.
- **Fase 1 (completada):** modelo de datos de proyectos/sesiones + navegación funcional (proyectos expandibles, selección de sesión, crear sesión, paneles ocultables, adjuntos responsive).
- **Fase 2 (completada, base):** `JsonSessionStore` con escritura atómica de `sessions.cache.json`, copia `.bak.json` con recuperación ante corrupción y journals JSONL por sesión tolerantes a líneas corruptas.
- **Fase 3 (completada, base):** chat real con streaming vía Microsoft Agent Framework + API OpenAI-compatible, ajustes de proveedor en `~/.config/Emily/settings.json` (UI modal ⚙), historial persistido por sesión, auto-título, error mostrado en el hilo sin persistirse.
- **Fase 4 (completada):** MCP (servidores stdio/HTTP/SSE gestionables desde Ajustes y `mcp.json`, con estado por servidor, activar/desactivar, edición, eliminación, prefijo `servidor__herramienta`, confirmación de herramientas no autoaprobadas y errores por servidor aislados), herramientas locales (`leer_archivo`, `listar_archivos`, `buscar_patron`, `proponer_cambio`, `ejecutar_comando`, `ejecutar_verificacion`, `analizar_seguridad`), tool calls con streaming y resultados visibles, verificaciones reales, análisis OWASP, y aplicación de cambios con aprobación, backup y reversión. Incluye arranque vacío sin datos semilla y caché de estado por proyecto (`state.cache.json`).
- **Fase 5 (completada):** checkpoints/compactación automática de sesiones largas y resumen incremental. `SessionCompactor` genera un checkpoint estructurado (decisiones, archivos mencionados, tareas pendientes, offset y SHA-256) cuando la ventana activa supera 10 turnos de usuario o 40 000 caracteres; el contexto enviado al agente es el resumen del checkpoint + la cola reciente (últimos 6 mensajes sin compactar, con presupuesto de 40 mensajes / 80 000 caracteres). Al cambiar de sesión/proyecto o cerrar la app se fuerza un checkpoint de la sesión activa. Si la ventana tiene poco contenido no se genera checkpoint.
- **Fase 6 (completada):** preflight PHP antes del diff (`php -l` + PHPStan bloqueantes y Pint `--test` como aviso sobre copia temporal), línea base automática de Refactor con comparación de regresiones, `metricas_proyecto`, heurísticas de IDOR/Form Requests y secretos (`.env`, configuración, historial Git), re-escaneo dirigido de archivos tocados, memoria por proyecto, presupuesto de tokens por sesión con avisos, `mover_archivo` de archivos/carpetas con actualización de namespaces e imports, `composer require` con confirmación y diff, proyecto de tests `Emily.Tests`.
- **Fase 7 (completada):** reglas por versión de Laravel, relaciones entre modelos, rutas y acciones de controladores en `ProjectMap`; recuperación de sesiones dañadas (caché, `.bak`, journals, checkpoints y aviso en la barra lateral); publicación self-contained ejecutada con el perfil `win-x64` y ZIP portable en `artifacts/release/`.

### 3.6 Estado funcional actual

- **Proveedor:** `OpenAiCompatibleAgentService` usa `OpenAIClient` + `AsIChatClient()` + `ChatClientAgent` con `RunStreamingAsync`; acepta URL base vacía de API key solo en hosts locales (`localhost`, `127.0.0.1`, `::1`, `0.0.0.0`). Emite eventos de texto, tool call y tool result, y ejecuta las herramientas con `FunctionInvokingChatClient` (integrado en el agente).
- **Prompt:** `PromptBuilder` inyecta proyecto, ruta, stack, rama, adjuntos, el modo activo (Desarrollo / Refactor / Sanitización), el resumen del último checkpoint de la sesión, memoria del proyecto (últimas 20 entradas), métricas (solo Refactor) y la línea base de Refactor; exige al agente usar `proponer_cambio` para cualquier modificación (sin escribir directamente).
- **Sesiones largas:** `WorkspaceService` guarda `checkpoint` en cada `CachedSession`; `LoadContextMessages` devuelve solo los mensajes posteriores al offset del checkpoint con límite de presupuesto, y `FlushSession` fuerza checkpoint al cambiar de sesión o cerrar la app.
- **Recuperación de sesiones:** `WorkspaceService.Hydrate` llama a `JsonSessionStore.RepairProject`, que reconstruye sesiones desde journals, limpia líneas corruptas con copia `.corrupt.bak`, usa la copia `.bak` si la caché principal está dañada y marca las sesiones afectadas; `RepairSessions` permite relanzar la reparación desde la UI.
- **Workspace:** `WorkspaceService` carga solo proyectos reales de `projects.json`, escanea stack/Info con `ProjectScanner`, persiste la instantánea y restaurar el proyecto/sesión/pestaña activos desde `state.cache.json`; `AppendMessage` guarda en journal y actualiza título/resumen/conteo; `UpdateSessionMode` persiste el modo.
- **Herramientas locales:** `ProjectToolFactory` expone `AIFunction` al agente; comandos permitidos (`php artisan`, `composer` incl. `require` con `confirmado=true`, `npm run/test/audit`, `vendor/bin/pint|phpstan`, `git` de solo lectura, `rg`) con bloqueo de metacaracteres, `..`, rutas absolutas y `migrate:fresh|reset|db:wipe`; timeout de 60s y sin claves API en el entorno de los procesos. `mover_archivo` admite archivos y carpetas y actualiza namespaces PHP e imports JS/Vue/TS; `metricas_proyecto` calcula tamaño, complejidad, acoplamiento y duplicación.
- **MCP:** `McpClientService` lee/crea `mcp.json`, sustituye `{projectPath}`, soporta transporte stdio (`command`/`args`/`env`) y HTTP/SSE (`url`/`headers`), expone las herramientas MCP como `AITool` con nombre `servidor__herramienta` y descripción `[MCP servidor]`; `ToolApprovalHandler` conectado a `MainViewModel` pide confirmación (Permitir/Denegar) salvo `autoApprove`; `StateChanged` refresca la lista de servidores y herramientas; `NewMcpServerCommand`/`SaveMcpServerCommand`/`CancelMcpEditCommand`, `GetServerStatuses`, `SaveServerAsync`, `SetServerEnabledAsync` y `RemoveServerAsync` permiten gestionar servidores desde Ajustes. Los fallos de un servidor se muestran como inactivos con warning sin bloquear la app.
- **Verificaciones y seguridad:** `VerificationService` detecta y ejecuta Pint, PHPStan, artisan test, scripts npm y npm audit (si falta php muestra «php no disponible»), captura la línea base de Refactor y la compara tras cada cambio; `SecurityScanner` detecta riesgos OWASP, IDOR/Form Requests sin autorización y secretos (`.env`, configuración, Git), con re-escaneo dirigido por archivos (`ScanFiles`). Ambos cachean resultados en `state.cache.json`.
- **Tests y distribución:** `Emily.Tests` (xUnit, `net10.0`) cubre propuestas/backups, persistencia de estado, compactación, escáner, métricas, reparación de sesiones y mapa del proyecto. La publicación self-contained se ejecuta con `dotnet publish Emily/Emily.csproj -p:PublishProfile=win-x64 --source https://api.nuget.org/v3/index.json`; el resultado queda en `artifacts/publish/win-x64/` y el ZIP portable en `artifacts/release/`.
- **Cambios:** `JsonChangeProposalService` persiste propuestas, genera diff unificado (`LineDiff`), aplica con backup y hash de integridad, descarta y revierte; la UI muestra las llamadas a herramientas y los cambios con modal de diff y aprobación explícita.
- **UI:** el hilo del chat muestra mensajes usuario/asistente, streaming en vivo, tool calls con estado/resultado, estados vacíos dinámicos, errores con estilo propio, composer con Enter para enviar / Shift+Enter nueva línea y auto-scroll. La barra lateral permite abrir proyectos reales y muestra el aviso de workspace vacío.
