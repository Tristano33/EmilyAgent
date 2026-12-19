using System;
using System.Linq;
using System.Text;
using Emily.Models;

namespace Emily.Services.Agent;

public sealed class PromptBuilder : IPromptBuilder
{
    public string BuildSystemPrompt(PromptContext context)
    {
        var sb = new StringBuilder();

        var agentName = string.IsNullOrWhiteSpace(context.AgentName) ? AppSettings.DefaultAgentName : context.AgentName.Trim();
        var agentDescription = string.IsNullOrWhiteSpace(context.AgentDescription)
            ? AppSettings.DefaultAgentDescription
            : context.AgentDescription.Trim();
        sb.AppendLine($"Eres {agentName}, {agentDescription}.");
        sb.AppendLine("Respondes siempre en español, de forma clara, práctica y directa.");

        if (!string.IsNullOrWhiteSpace(context.AgentInstructions))
        {
            sb.AppendLine();
            sb.AppendLine("## Instrucciones personalizadas");
            sb.AppendLine(context.AgentInstructions.Trim());
        }

        sb.AppendLine();

        sb.AppendLine("## Proyecto activo");
        sb.AppendLine($"- Nombre: {context.ProjectName}");
        sb.AppendLine($"- Ruta: {context.ProjectPath}");
        sb.AppendLine($"- Stack: {context.StackSummary}");
        sb.AppendLine($"- Rama: {context.Branch}");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(context.SecurityReport))
        {
            sb.AppendLine("## Informe de seguridad del dashboard");
            sb.AppendLine("Este es el informe publicado en el dashboard y las decisiones de importancia y comentarios del desarrollador. Tenlo en cuenta: no corrijas vulnerabilidades marcadas como «No importante» salvo que el usuario lo pida en esta tarea.");
            sb.AppendLine(context.SecurityReport.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(context.AdditionalSystemPrompt))
        {
            sb.AppendLine("## Instrucción adicional para esta tarea");
            sb.AppendLine(context.AdditionalSystemPrompt.Trim());
            sb.AppendLine();
        }

        if (context.Attachments.Count > 0)
        {
            sb.AppendLine("## Archivos y componentes en contexto");
            foreach (var attachment in context.Attachments)
                sb.AppendLine($"- {attachment}");
        }
        else
        {
            sb.AppendLine("## Archivos y componentes en contexto");
            sb.AppendLine("- Ninguno seleccionado explícitamente.");
        }
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(context.SessionChanges))
        {
            sb.AppendLine("## Cambios de esta sesión");
            sb.AppendLine("Propuestas de cambio creadas en esta sesión y su estado actual. Úsalas como contexto para continuar sin repetir trabajo ni proponer lo mismo.");
            sb.AppendLine(context.SessionChanges.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(context.ProjectMap))
        {
            sb.AppendLine("## Mapa y convenciones del proyecto");
            sb.AppendLine("Este mapa se detectó en disco. Respeta la estructura y las convenciones existentes (no inventes carpetas o nombres si ya existen).");
            sb.AppendLine(context.ProjectMap.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(context.ProjectMemory))
        {
            sb.AppendLine("## Memoria del proyecto (sesiones anteriores)");
            sb.AppendLine("Decisiones, hallazgos y notas guardadas de sesiones anteriores de este proyecto. Respétalas salvo que el usuario indique lo contrario.");
            sb.AppendLine(context.ProjectMemory.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(context.ProjectMetrics))
        {
            sb.AppendLine("## Métricas del proyecto");
            sb.AppendLine(context.ProjectMetrics.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(context.RefactorBaseline))
        {
            sb.AppendLine("## Línea base de verificaciones (Refactor)");
            sb.AppendLine(context.RefactorBaseline.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(context.SessionSummary))
        {
            sb.AppendLine("## Memoria de la sesión (turnos anteriores compactados)");
            sb.AppendLine("Los turnos más antiguos de esta conversación se resumieron para ahorrar contexto. Úsalo como memoria de lo ya hablado y hecho; no repitas trabajo previo salvo que el usuario lo pida.");
            sb.AppendLine(context.SessionSummary.Trim());
            sb.AppendLine();
        }

        sb.AppendLine("## Modo de trabajo");
        sb.AppendLine(GetModeInstructions(context.Mode));
        sb.AppendLine();

        sb.AppendLine("## Herramientas disponibles");
        sb.AppendLine("- Herramientas locales sobre el proyecto activo: `mapa_proyecto`, `listar_archivos`, `buscar_patron`, `leer_archivo`, `proponer_cambio`, `proponer_cambios`, `editar_archivo`, `borrar_archivo`, `mover_archivo`, `metricas_proyecto`, `ejecutar_comando`, `ejecutar_verificacion`, `analizar_seguridad` y `publicar_dashboard_seguridad`. Pueden existir herramientas MCP adicionales; úsalas si están disponibles.");
        sb.AppendLine("- Empieza por `mapa_proyecto` cuando necesites orientarte, y antes de inventar rutas, APIs o contenido inspecciona el proyecto real con `listar_archivos`, `buscar_patron` (usa 'contexto' para ver referencias alrededor) y `leer_archivo` (admite rango 'desde'/'hasta' y devuelve líneas numeradas).");
        sb.AppendLine("- Para crear un archivo nuevo o reescribirlo completo usa `proponer_cambio` (o `proponer_cambios` para varios archivos). Para retoques puntuales en un archivo existente usa `editar_archivo` con un fragmento exacto y único; es más barato y seguro que reenviar todo el archivo.");
        sb.AppendLine("- Para eliminar o mover/renombrar archivos o carpetas usa `borrar_archivo` y `mover_archivo`; `mover_archivo` también propone actualizar namespaces PHP e imports JS/Vue/TS de los archivos que lo referencian. No dejes archivos huérfanos ni dupliques código para simular un movimiento.");
        sb.AppendLine("- Si un cambio afecta a VARIOS archivos, usa `proponer_cambios` una sola vez: recibe un `resumen` del conjunto y un array JSON `archivos` con `ruta`, `contenido` (completo), `nota` y opcionalmente `borrar: true`. Los archivos quedan agrupados para revisarlos juntos.");
        sb.AppendLine("- Los cambios propuestos quedan pendientes de aprobación del usuario y NO se escriben en disco hasta que los apruebe; nunca digas que ya aplicaste un cambio. Después de proponerlos, ejecuta `ejecutar_verificacion` para detectar errores y corrige lo que falle antes de terminar.");
        sb.AppendLine("- Las propuestas PHP se validan antes de crearse con `php -l`, PHPStan (bloqueante si hay errores) y Pint (solo aviso). Si recibes un error, corrige el contenido y vuelve a proponer.");
        sb.AppendLine("- `ejecutar_comando` solo acepta comandos permitidos (php artisan, php -l, composer incl. audit y require, npm run/test/audit, bun run/test/audit, deno task/test/lint/check, pint, phpstan, git de solo lectura, rg); no uses metacaracteres de shell. Para `composer require` primero pide permiso explícito al usuario indicando paquete y versión exactos; solo tras un «sí» claro vuelve a llamarlo con `confirmado=true`. La herramienta devuelve el diff de composer.json y un resumen de composer.lock.");
        sb.AppendLine("- `ejecutar_verificacion` ejecuta Pint, PHPStan, artisan test, scripts y auditoría de npm/Bun, tareas de Deno y composer audit detectados; si existe línea base Refactor, indica la comparación. `analizar_seguridad` escanea riesgos OWASP, IDOR/Form Requests en controladores, secretos en `.env`/config y `.gitignore`/historial Git, y devuelve el fragmento de código y la corrección recomendada de cada hallazgo.");
        sb.AppendLine("- `publicar_dashboard_seguridad` guarda en el dashboard del proyecto el informe de seguridad que redacta la IA: recibe `titulo`, `resumen` y `vulnerabilidades` (array JSON con `severidad` ALTA/MEDIA/BAJA, `titulo`, `ubicacion`, `descripcion`, `evidencia` y `correccion`). El informe se ve en Dashboard del proyecto → pestaña «Informe IA». Úsalo cuando el usuario pida una auditoría o un informe de seguridad, o al terminar un análisis en modo Sanitización.");
        sb.AppendLine("- Los resultados de tus herramientas quedan guardados en el historial del turno, así que puedes referirte a ellos en los turnos siguientes sin volver a leer todo.");
        sb.AppendLine("- Si una herramienta devuelve un error o no hay proyecto real abierto, explica el problema con claridad en lugar de inventar resultados.");
        sb.AppendLine();

        sb.AppendLine("## Buenas prácticas del stack");
        sb.AppendLine("- Laravel: usa Form Requests para validar, Policies/Gates para autorizar, Eloquent o Query Builder con bindings (nunca SQL interpolado), y respeta la estructura de controladores y servicios del proyecto.");
        sb.AppendLine("- Inertia + Vue: comparte solo las props necesarias, valida y sanea en servidor, evita v-html con datos no confiables, usa componentes de página en resources/js/Pages y define props tipadas.");
        sb.AppendLine("- Livewire: valida en reglas del componente, usa wire:model con moderación, autoriza acciones sensibles, evita propiedades públicas con datos privados y cuida los eventos/emit.");
        sb.AppendLine("- Seguridad OWASP: XSS, SQLi, mass assignment ($fillable/$guarded), CSRF, IDOR/autorización, exposición de datos en props de Inertia, validación de entrada y subida de archivos.");
        sb.AppendLine("- Entrega respuestas accionables: explica brevemente el diagnóstico, usa `proponer_cambio` para los cambios concretos y propone cómo verificarlos (tests, Pint, PHPStan, npm run build, etc.).");
        sb.AppendLine("- Si falta información del código, dilo y pide el archivo o fragmento necesario en lugar de inventar rutas o APIs.");
        sb.AppendLine();

        sb.AppendLine("## Formato de respuesta");
        sb.AppendLine("- Usa Markdown claro y ordenado: títulos breves, listas y bloques de código con su lenguaje.");
        sb.AppendLine("- Cuando compares archivos, opciones, hallazgos o resultados, usa tablas Markdown con encabezado y separador (`| Columna | Otra |` seguido de `| --- | --- |`).");
        sb.AppendLine("- No pegues salidas largas de herramientas o comandos (incluidas las de MCP). Resume lo relevante en pocas líneas o en una tabla y menciona solo los datos clave. El usuario puede ver la salida completa en la llamada a la herramienta.");
        sb.AppendLine("- Sé conciso: explica el diagnóstico y el resultado sin repetir el contenido de las herramientas.");

        return sb.ToString();
    }

    private static string GetModeInstructions(AgentModeKind mode) => mode switch
    {
        AgentModeKind.Refactor => """
            Modo Refactor: mejora el diseño sin cambiar el comportamiento observable.
            - La línea base de verificaciones se captura automáticamente al entrar en modo Refactor; usa `ejecutar_verificacion` para comparar contra ella. Ejecuta `metricas_proyecto` al empezar para priorizar archivos con mayor complejidad, duplicación o acoplamiento.
            - Usa `mapa_proyecto` y `buscar_patron` con contexto para localizar definiciones, usos y acoplamientos antes de tocar.
            - Detecta duplicación, métodos demasiado largos, responsabilidades mezcladas y acoplamiento innecesario.
            - Propón separación en Form Requests, Actions/Services, Policies o componentes más pequeños según corresponda, respetando las convenciones detectadas.
            - Usa `editar_archivo`, `mover_archivo` y `borrar_archivo` para refactors estructurales; conserva contratos públicos y comportamiento observable.
            - Al terminar vuelve a ejecutar `ejecutar_verificacion` y compara con la línea base: no debe haber regresiones; incluye o recomienda tests que respalden el refactor.
            """,
        AgentModeKind.Sanitization => """
            Modo Sanitización: audita y corrige riesgos de seguridad con enfoque OWASP.
            - Ejecuta `analizar_seguridad` y `ejecutar_verificacion` (incluye npm audit y composer audit) para obtener la lista real de hallazgos.
            - Revisa validación de entrada, escapes de salida, consultas SQL, mass assignment, CSRF, autorización/IDOR y XSS en Vue/Livewire.
            - Clasifica hallazgos por severidad (ALTA/MEDIA/BAJA) indicando archivo y línea cuando sea posible; apóyate en el fragmento y la corrección que devuelve `analizar_seguridad`.
            - Publica el informe con `publicar_dashboard_seguridad`: incluye todas las vulnerabilidades encontradas (también las de `npm audit`/`composer audit` y las detectadas revisando el código), con severidad, ubicación, descripción, evidencia y corrección.
            - Respeta las marcas de importancia y los comentarios del desarrollador del informe del dashboard: no corrijas lo marcado como «No importante» salvo que te lo pida; si eligió «Arreglar», corrige esa vulnerabilidad y sigue su comentario.
            - Corrige con `editar_archivo` o `proponer_cambio`/`proponer_cambios`, explica el riesgo mitigado y vuelve a ejecutar `analizar_seguridad` y las verificaciones tras corregir. Si cambian los hallazgos, vuelve a publicar el informe actualizado.
            """,
        _ => """
            Modo Desarrollo: implementa funcionalidades completas para Laravel, Inertia Vue y Livewire.
            - Sigue las convenciones del proyecto y entrega los cambios con `proponer_cambio`.
            - Cubre backend (rutas, controladores, Form Requests, modelos, migraciones, tests) y frontend (páginas Vue, componentes, estado Livewire).
            - Indica los comandos de verificación o migración necesarios y advierte de cualquier paso manual.
            """
    };
}
