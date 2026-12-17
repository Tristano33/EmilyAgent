# Qué le falta al agente para programar, refactorizar y sanitizar en Laravel

Estado revisado y actualizado tras implementar la primera tanda de mejoras.

## 1. Ciclo editar → verificar → corregir

### Implementado

- Las propuestas PHP se validan con `php -l` antes de crearse (`proponer_cambio`, `proponer_cambios`, `editar_archivo`); si hay error de sintaxis no se crea la propuesta y el agente recibe el error para corregirlo.
- Las llamadas a herramientas y sus resultados se guardan en el journal del turno y se reconstruyen en el historial que se envía al agente; el chat también las muestra al recargar la sesión. Los checkpoints incluyen los nombres de las herramientas usadas.
- Al aplicar o revertir cambios se ejecutan automáticamente las verificaciones detectadas y el escáner de seguridad, y se refrescan el panel de verificaciones y los hallazgos.
- El agente tiene un límite de 12 rondas de herramientas por turno.
- Existe reversión por archivo y ahora también reversión en lote de todos los cambios aplicados ("Revertir aplicados" en el panel de Cambios), con confirmación.

### Pendiente

- Línea base de tests antes de un refactor: hoy solo se pide en el prompt del modo Refactor; no hay comparación automática antes/después ni bloqueo si empeoran los tests.
- No aplica `Pint`/`PHPStan`/tests automáticamente sobre la propuesta antes de crear el diff (solo `php -l`); la verificación completa ocurre al aplicar o cuando el agente llama a `ejecutar_verificacion`.
- No hay presupuesto de tokens por sesión ni aviso al agotarlo.

## 2. Herramientas de edición

### Implementado

- `editar_archivo(ruta, buscar, reemplazar, nota)`: edición puntual por reemplazo exacto de una única coincidencia.
- `borrar_archivo(ruta, nota)` y `mover_archivo(origen, destino, nota)`: propuestas de borrado y de movimiento/renombrado agrupadas, con backup y reversión. Las propuestas de borrado se muestran como «eliminado» y el diff muestra la eliminación completa.
- `leer_archivo(ruta, desde, hasta)`: devuelve líneas numeradas y acepta rango de líneas.
- `buscar_patron(patron, extension, contexto)`: incluye líneas de contexto alrededor de cada coincidencia (0–5).
- `ejecutar_comando` permite `composer audit` y `php -l <archivo.php>`.
- `mapa_proyecto`: mapa real del proyecto (rutas, controladores, modelos, Form Requests, Policies, migraciones, vistas Blade, páginas/componentes Vue, Livewire, tests, dependencias de `composer.json` y convenciones detectadas).

### Pendiente

- `composer require` sigue bloqueado (se usa para no modificar dependencias sin control).
- `mover_archivo` no mueve carpetas completas ni actualiza automáticamente los `use`/imports de PHP o JS.
- El mapa no analiza relaciones ni contenido de rutas/controladores, solo la estructura y dependencias.

## 3. Sanitización

### Implementado

- Reglas nuevas en `SecurityScanner`: `env()` fuera de `config/`, secretos/claves hardcodeadas, CSRF desactivado con comodín, asignación masiva con `request()->all()`, subida de archivos con nombre original, superglobales directas, SQL raw con concatenación. Se mantienen las reglas anteriores y se ignoran comentarios.
- Cada hallazgo guarda fragmento de código (`Snippet`) y corrección recomendada (`Remediation`); la pestaña Seguridad y la herramienta `analizar_seguridad` los muestran.
- `VerificationService` detecta y ejecuta `composer audit` además de Pint, PHPStan, artisan test, scripts npm y npm audit.
- Tras aplicar o revertir cambios se re-escanea la seguridad automáticamente.

### Pendiente

- Detección heurística de autorización/IDOR (falta de `authorize`/Policy en controladores) y de la ausencia de Form Requests.
- Escaneo de secretos en archivos de configuración/entorno y en historial de Git.
- Re-escaneo dirigido solo a los archivos tocados (hoy se re-escanea el proyecto completo, con caché de estado).

## 4. Refactor

### Implementado

- El prompt del modo Refactor pide línea base con `ejecutar_verificacion` antes de tocar, mapa del proyecto, uso de `editar_archivo`/`mover_archivo`/`borrar_archivo` y comparación al terminar.
- Ya existen herramientas de renombrar, mover y borrar archivos.

### Pendiente

- Análisis de duplicación, tamaño, complejidad y acoplamiento.
- Comparación automática de la línea base de verificaciones (antes/después).

## 5. Contexto del proyecto

### Implementado

- El prompt inyecta el mapa del proyecto y las convenciones detectadas, además de las dependencias declaradas en `composer.json`, la versión de Laravel del stack y la rama.
- La herramienta `mapa_proyecto` expone el mismo mapa al agente.

### Pendiente

- Memoria por proyecto: los checkpoints siguen siendo por sesión; una sesión nueva no recuerda hallazgos ni decisiones de sesiones anteriores del mismo proyecto.
- Convenciones específicas por versión de Laravel (por ejemplo, estructura de bootstrap o de rutas según versión): se apoya en el mapa real y en la versión detectada, pero no hay reglas por versión.

## Orden recomendado (siguiente tanda)

| Prioridad | Cambio | Impacto |
| --- | --- | --- |
| 1 | Línea base automática de tests y comparación antes/después en Refactor | Evita regresiones al refactorizar |
| 2 | Heurísticas de autorización/IDOR y Form Requests en el escáner | Mejora la sanitización |
| 3 | Memoria por proyecto (decisiones y hallazgos compartidos entre sesiones) | Continuidad en proyectos largos |
| 4 | Métricas de complejidad/duplicación para Refactor | Mejores decisiones de refactor |
| 5 | Presupuesto de tokens y aviso de límite | Control de coste |
