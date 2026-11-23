# ADR-0014: El hilo de un Codex en herdr se obtiene del panel

- Estado: **Aceptada**
- Fecha: 2026-11-23
- Amplía: [ADR-0003](0003-identidad-y-nombres.md) (cómo se obtiene el `thread_id` de Codex) y [ADR-0008](0008-el-nombre-sigue-a-la-sesion.md) (punto 5)
- Corrige: [ADR-0007](0007-lanzador-setup-y-convivencia-herdr.md) (`shepherd launch` como comando de `herdr agent start`)
- Relacionadas: [ADR-0002](0002-entrega-y-despertar.md), [ADR-0013](0013-el-panel-de-herdr-conserva-el-nombre.md)

## Contexto

- Para despertar a un Codex, el broker necesita su `thread_id` (`codex queue --thread`, ADR-0002).
- Hoy el shim solo lo aprende del `_meta` de una llamada a una herramienta de shepherd (ADR-0003). Un Codex que no ha usado shepherd no tiene hilo en el broker y el aviso no se envía. Hasta el punto 1 de este cambio, además, no quedaba en el log.
- Caso observado el 2026-11-23: en `shepherd.db`, **ninguna** de las 19 filas de Codex creadas desde el 14 de noviembre tenía `thread_id`. Un Claude envió dos encargos a dos Codex de otros proyectos, que nunca se enteraron. En otro proyecto, un Claude esperaba respuesta de un Codex en la misma situación.
- Lo mismo pasa cada vez que herdr restaura una sesión: reanuda Codex con un proceso nuevo, y el shim no tiene hilo hasta que alguien escribe en el panel y Codex llama a una herramienta de shepherd.
- herdr sí conoce el hilo: la integración de herdr con Codex lo publica en `herdr pane list` como `agent_session.value` del panel.
- ADR-0003 preveía cruzar el `thread_id` con `herdr pane list`, pero eso no se implementó.
- Comprobado el 2026-11-23 con herdr 0.9.5 y Codex 0.171.0:
  - `herdr pane process-info --pane wC:p2` devuelve los procesos en primer plano del panel. En este caso, `node.exe` (pid 18980, `codex.js`) sobre el shell 22156.
  - La clave de sesión del shim era `codex:pid:10256` (`codex.exe`), y el padre de 10256 es 18980.
  - La cadena `codex.exe` → `node.exe` → shell identifica el panel exacto, aunque haya dos Codex en la misma carpeta (w8:p2 y w8:p4).

## Decisión

**El shim de un Codex en Windows busca su panel de herdr por la cadena de procesos y toma el hilo del panel.**

1. **Cuándo.** Al registrarse, si el agente es Codex, el nodo es Windows, herdr está disponible y todavía no hay `thread_id`. Repite la búsqueda cada **30 s** hasta tener hilo, sea por herdr o por `_meta`. Después ya no consulta herdr.
2. **Cómo empareja.**
   1. Calcula los antecesores de su proceso: el agente (`codex.exe`) y sus padres hasta el shell.
   2. `herdr pane list`: se queda con los paneles con `agent: codex`.
   3. Para cada uno, `herdr pane process-info --pane <id>`. El panel es el suyo si algún pid de `foreground_processes` está entre sus antecesores.
   4. Si ese panel tiene `agent_session.value`, ese es el hilo.
   **Nunca** empareja por carpeta: con dos Codex en la misma carpeta, el hilo de uno podría acabar en el otro.
3. **Qué hace con el hilo.** Lo mismo que con el del `_meta`: `ObserveThreadIdAsync` → `identify`. Así se aplica sin cambios el punto 5 de ADR-0008: si una fila desconectada de Codex tenía ese hilo, la sesión recupera su nombre y su buzón. Una sesión que herdr restaura vuelve con su nombre de antes.
4. **El panel.** `identify` gana un campo opcional `herdr_pane_id` y el broker lo guarda en la fila. Así `list_agents` muestra el panel también para Codex. Un broker antiguo ignora el campo.
5. **El `_meta` manda.** Si llega un `thread_id` por `_meta` distinto del de herdr, gana el de `_meta`, porque es Codex quien lo dice. Ya ocurre así: `ObserveThreadIdAsync` se queda con el último que ve.
6. **Fallos.** Si herdr no responde, devuelve un error o no hay coincidencia, el shim lo intenta en la siguiente vuelta y deja una línea en el log del shim solo la primera vez.

### Corrección de ADR-0007

ADR-0007 dice que `shepherd launch` funciona "con `herdr agent start <nombre> --kind … --pane … -- …` con `shepherd launch` como comando". No es así: `herdr agent start --kind codex` ejecuta siempre el ejecutable propio del tipo (`codex`), y en la sesión de herdr solo se guardan `managed_agent_kind` y `agent_session`, no un comando. Lo que sí funciona es pasar los argumentos de `launch` después de `--`:

```
herdr agent start <nombre> --kind codex --pane <id> -- -c 'mcp_servers.shepherd.env.SHEPHERD_NAME="<nombre>"' "<primer mensaje>"
```

`herdr agent start` hay que lanzarlo **desde otro panel**: el panel de destino tiene que estar libre en el prompt del shell (`agent_pane_busy` si no).

## Alternativas descartadas

- **Emparejar por carpeta:** ambiguo con dos Codex en la misma carpeta, que es un caso real.
- **Leer la base de estado de Codex (`~/.codex/state_*.sqlite`):** funcionaría también fuera de herdr, pero depende de un formato interno de Codex que puede cambiar en cualquier versión.
- **Que el broker haga la búsqueda:** el broker ya ejecuta herdr, pero cuando adopta un nombre por hilo tendría que avisar al shim con una notificación nueva. Si la busca el shim, se reutiliza `identify`, que ya devuelve el nombre resultante.

## Consecuencias

- Un Codex en un panel de herdr se puede despertar en cuanto herdr conoce su hilo, sin que tenga que usar shepherd antes. Al restaurar herdr, recupera su nombre y su buzón.
- Queda sin resolver: un Codex recién abierto en el que nadie ha escrito no tiene hilo en ningún sitio. Hasta el primer mensaje (del usuario o el `--prompt` de `launch`) no se le puede despertar. El punto 1 de este cambio hace que el remitente lo sepa (`NotWoken` en el resultado de `send`/`reply`).
- Fuera de herdr y en WSL nada cambia: el hilo sigue llegando por `_meta`.
- Coste: mientras un Codex no tiene hilo, su shim ejecuta `herdr pane list` y un `process-info` por panel de Codex cada 30 s.
- Depende del formato JSON de `herdr pane list` y `pane process-info` (herdr 0.9.5). Si cambia, la búsqueda deja de encontrar el panel y se vuelve al comportamiento actual, sin romper nada más.
