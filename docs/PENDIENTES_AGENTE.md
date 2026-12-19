# Qué le falta al agente para programar, refactorizar y sanitizar en Laravel

Estado revisado tras la segunda tanda de mejoras (verificaciones previas, línea base de Refactor, métricas, IDOR/Form Requests, secretos, re-escaneo dirigido, memoria por proyecto, presupuesto de tokens, `mover_archivo` ampliado, `composer require` con confirmación, tests del propio Emily y publicación self-contained verificada y recuperación de sesiones dañadas).

## 1. Ciclo editar → verificar → corregir

### Implementado

- Las propuestas PHP pasan un preflight antes de crearse (`proponer_cambio`, `proponer_cambios`, `editar_archivo`, `mover_archivo`): `php -l` + PHPStan sobre una copia temporal en `<root>/.emily-tmp/preflight_<guid>/` (bloqueantes) y Pint `--test` (solo aviso). El temporal se borra siempre al terminar. Si `php -l` o PHPStan fallan, no se crea la propuesta y el agente recibe el error.
- Las llamadas a herramientas y sus resultados se guardan en el journal del turno y se reconstruyen en el historial que se envía al agente; el chat también las muestra al recargar la sesión. Los checkpoints incluyen los nombres de las herramientas usadas.
- Al aplicar o revertir cambios se ejecutan automáticamente las verificaciones detectadas y el escáner de seguridad (dirigido a los archivos cambiados cuando ya hay un escaneo previo), y se refrescan el panel de verificaciones y los hallazgos.
- El agente tiene un límite de 12 rondas de herramientas por turno.
- Existe reversión por archivo y reversión en lote de todos los cambios aplicados («Revertir aplicados» en el panel de Cambios), con confirmación.
- Línea base de Refactor: se captura una única línea base por proyecto al entrar en modo Refactor (`ProjectStateCache.RefactorBaseline`) y, tras cada cambio aplicado o revertido, se compara con las verificaciones actuales; las regresiones se muestran como aviso de error en el panel de Cambios. `ejecutar_verificacion` muestra la línea base y su comparación.
- Presupuesto de tokens por sesión (`AppSettings.TokenBudgetPerSession`, por defecto 200 000, configurable en Ajustes). El uso se acumula por sesión en `ProjectStateCache.SessionTokensUsed` (tokens reales del proveedor o estimación por caracteres). La barra de estado muestra el consumo; se avisa al 80 % y al agotarse el presupuesto.

### Pendiente

- Bloqueo duro al superar el presupuesto (hoy solo avisa; se puede seguir enviando).
- Ejecutar la suite de tests completa en el preflight (hoy solo `php -l` + PHPStan + Pint `--test`).

## 2. Herramientas de edición

### Implementado

- `editar_archivo(ruta, buscar, reemplazar, nota)`: edición puntual por reemplazo exacto de una única coincidencia.
- `borrar_archivo(ruta, nota)` y `mover_archivo(origen, destino, nota)`: propuestas agrupadas con backup y reversión.
  - `mover_archivo` admite archivos y carpetas (hasta 200 entradas) y destino carpeta (o terminado en `/`).
  - Recalcula namespaces PHP bajo `App\` y actualiza FQN/`use` en PHP de `app`, `routes`, `config`, `database` y `tests` (máx. 40 archivos, 512 KB) e imports relativos/`@/` en JS/Vue/TS. Todo en un único `ProposeBatch`.
- `leer_archivo(ruta, desde, hasta)` y `buscar_patron(patron, extension, contexto)`.
- `mapa_proyecto` con estructura, dependencias y convenciones detectadas, más reglas por versión de Laravel (10/11/12 y anteriores), relaciones entre modelos (`$this->hasMany`, `belongsTo`, `belongsToMany`, etc.), rutas literales con su controlador/acción y acciones públicas de cada controlador. `metricas_proyecto` calcula tamaño, complejidad aproximada, acoplamiento y duplicación de funciones.
- `ejecutar_comando` permite además `composer require` (con `confirmado=true` obligatorio; sin él pide confirmación explícita), `composer audit` y `php -l <archivo.php>`. Al ejecutar `composer require` se muestra el diff LCS de `composer.json` y un resumen de cambios de `composer.lock`.

### Pendiente

- Las rutas se muestran literales: no se resuelven prefijos de grupo ni middlewares aplicados por ruta.
- Las relaciones se detectan por el primer argumento de `$this->...(...::class)`; no se resuelven relaciones polimórficas dinámicas ni relaciones declaradas en traits.

## 3. Sanitización

### Implementado

- Reglas OWASP ampliadas: `env()` fuera de `config/`, secretos/claves hardcodeadas, CSRF con comodín, asignación masiva, subida con nombre original, superglobales, SQL raw, entre otras; se ignoran comentarios. Cada hallazgo guarda fragmento y remediación.
- Detección heurística de autorización/IDOR en acciones `store`/`update`/`destroy` de controladores (route model binding o parámetros sin `authorize`) y de Form Requests sin `authorize()`, más aviso de validación inline sin Form Request.
- Secretos en `.env`/configuración, `.env` versionado en Git y búsqueda de secretos en el historial de Git (últimos 30 commits), con valores enmascarados.
- Re-escaneo dirigido: `ScanFiles` re-analiza solo los archivos tocados y conserva los hallazgos del resto; si no había escaneo previo, escanea el proyecto completo.
- Tras aplicar o revertir cambios se re-escanea la seguridad automáticamente.

### Pendiente

- Las heurísticas de autorización son aproximadas (no resuelven Policies/Gates reales ni middleware a nivel de ruta).

## 4. Refactor

### Implementado

- El prompt del modo Refactor usa `metricas_proyecto`, la línea base automática y la comparación al terminar.
- Herramientas de renombrar, mover (archivos y carpetas con actualización de namespaces/imports) y borrar archivos.
- Métricas estáticas: archivos/líneas, mayores archivos, métodos largos, alta complejidad, acoplamiento (`use`) y duplicación por cuerpo de función idéntico.

### Pendiente

- Las métricas son estimaciones estáticas por expresiones regulares, no un AST completo.

## 5. Contexto del proyecto

### Implementado

- El prompt inyecta mapa, convenciones, dependencias, versión de Laravel y rama.
- El mapa incluye reglas específicas de la versión de Laravel detectada (bootstrap/app.php y providers en 11/12; Kernel, RouteServiceProvider y config/app.php en 10 y anteriores).
- Memoria por proyecto (`ProjectStateCache.ProjectMemory`): se añade al publicar un informe de seguridad y al compactar sesiones; las últimas 20 entradas se inyectan en el prompt (sección Memoria del proyecto) y el agente dispone de ella en sesiones nuevas del mismo proyecto.

### Pendiente

- (ninguno en esta sección)

## 6. Calidad y distribución de Emily

### Implementado

- Proyecto de tests `Emily.Tests` (xUnit, `net10.0`) con pruebas de:
  - `JsonChangeProposalService` (aplicar/revertir y borrar archivo nuevo al revertir).
  - `JsonProjectStateStore` (persistencia de línea base, memoria y tokens por sesión).
  - `SessionCompactor` (umbral y checkpoint).
  - `SecurityScanner` (IDOR ausente/presente, secretos `.env`, re-escaneo dirigido).
  - `ProjectMetrics`.
- Recuperación de sesiones dañadas: `JsonSessionStore.RepairProject` revisa la caché, la copia `.bak` y los journals; reconstruye sesiones huérfanas desde su journal, quita líneas corruptas guardando antes `.corrupt.bak`, reconstruye checkpoints inválidos, marca las sesiones afectadas con aviso ⚠ y conserva el resto. Se ejecuta al abrir el proyecto y hay botón «⚠ Reparar sesiones dañadas» en la barra lateral. Las pruebas cubren reparación, uso de copia de seguridad y mapa.
- Tests en ejecución: 12/12 correctos.
- Publicación self-contained ejecutada y empaquetada:

```bash
dotnet publish Emily/Emily.csproj -p:PublishProfile=win-x64 --source https://api.nuget.org/v3/index.json
```

Genera `artifacts/publish/win-x64/` con `Emily.exe`, runtime de .NET incluido (unos 220 MB) y el ZIP portable `artifacts/release/Emily-0.1.0-win-x64.zip` (75 MB). El perfil está en `Emily/Properties/PublishProfiles/win-x64.pubxml`. No se abrió la app publicada para probarla visualmente.

### Pendiente

- Instalador (MSIX/Inno Setup) y firma del ejecutable: no hay Inno Setup, NSIS ni WiX en esta máquina; por ahora la distribución es el ZIP portable.
- Probar el ZIP en una máquina sin SDK de .NET y revisar visualmente la UI en ejecución.

## Orden recomendado (siguiente tanda)

| Prioridad | Cambio | Impacto |
| --- | --- | --- |
| 1 | Instalador firmado y prueba del ZIP en una máquina sin .NET | Distribución final |
| 2 | Bloqueo duro al agotar el presupuesto de tokens | Control de coste real |
| 3 | Resolver prefijos de grupo y middlewares en rutas | Contexto más preciso |
