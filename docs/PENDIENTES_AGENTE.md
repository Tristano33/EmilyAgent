# Qué le falta al agente para programar, refactorizar y sanitizar en Laravel

Revisión del estado actual (herramientas, prompt, orquestación, verificaciones y escáner de seguridad).

## 1. Ciclo editar → verificar → corregir

- No valida lo que propone: `proponer_cambio` y `proponer_cambios` no ejecutan `php -l`, Pint, PHPStan ni tests. El agente puede terminar con errores de sintaxis.
- No hay límite explícito de rondas de herramientas ni presupuesto de tokens.
- Las llamadas a herramientas no se guardan en el historial del journal: solo el texto final de cada turno. En el siguiente turno el agente no recuerda qué leyó ni qué devolvió un comando.
- No hay rollback de cambios aplicados ni opción de "aplicar y volver a verificar".

## 2. Herramientas de edición

- `proponer_cambio` exige el archivo completo. No hay edición por fragmento ni patch.
- No puede borrar, mover ni renombrar archivos o carpetas.
- `leer_archivo` no acepta rango de líneas ni números de línea.
- `buscar_patron` es solo regex: no responde "dónde se usa esta clase o método" con contexto.
- `ejecutar_comando` no permite `composer audit`, `composer require` ni `php -l`.
- Falta un mapa del proyecto Laravel: rutas, controladores, modelos, migraciones, Form Requests, Policies, componentes Vue/Livewire y sus relaciones. `ProjectScanner` solo detecta versiones.

## 3. Sanitización

- `SecurityScanner` usa 8 reglas regex línea a línea. No detecta:
  - falta de autorización o IDOR,
  - CSRF desactivado,
  - ausencia de Form Requests,
  - `env()` fuera de config,
  - secretos hardcodeados,
  - subidas de archivos inseguras,
  - `DB::raw` con concatenación.
- Los hallazgos solo tienen `archivo:línea` y título, sin fragmento de código ni explicación.
- No hay escaneo de secretos ni de dependencias PHP vulnerables (`composer audit`).
- No hay re-escaneo dirigido de los archivos tocados después de corregir.
- No hay corrección guiada por hallazgo: el escáner guarda hallazgos y nada más.

## 4. Refactor

- El modo Refactor solo cambia las instrucciones del prompt; las herramientas y la verificación son las mismas.
- No ejecuta tests antes de tocar (línea base) ni después.
- No hay análisis de duplicación, tamaño, complejidad ni acoplamiento.
- Sin herramientas de renombrar, mover y borrar, no puede hacer refactors estructurales.

## 5. Contexto del proyecto

- El prompt solo lleva nombre, ruta, stack y rama. No inyecta `composer.json`, estructura de carpetas ni convenciones detectadas (¿usa Actions, Services, Form Requests?).
- No conoce la versión concreta de Laravel para aplicar sus convenciones.
- No hay memoria por proyecto: los checkpoints son por sesión. Una sesión nueva olvida hallazgos y decisiones anteriores.

## Orden recomendado

| Prioridad | Cambio | Impacto |
| --- | --- | --- |
| 1 | Guardar tool calls y resultados en el historial y verificar automáticamente (`php -l`, Pint, PHPStan, tests filtrados) al proponer o aplicar | Evita entregar código roto |
| 2 | Editar por reemplazo, borrar/mover/renombrar, leer con rango, permitir `composer audit` | Hace posible programar y refactorizar en serio |
| 3 | Ampliar el escáner, mostrar el código del hallazgo, escanear secretos y corregir guiado por hallazgo | Mejora la sanitización |
| 4 | Mapa del proyecto Laravel y convenciones en el prompt | Menos errores de rutas y APIs |
| 5 | Límite de rondas, línea base de tests y rollback | Seguridad y control de coste |
