# Guía de Stratum

La referencia completa, en español. Para empezar, el [README](../README.md) (en inglés) y el [ejemplo](../examples/shop/README.md).

Stratum genera microservicios .NET 10 desde la línea de comandos o desde un editor visual (`stratum studio`) que nacen con lo que cualquier equipo serio exige siempre igual: estructura, observabilidad, errores, configuración validada, tests, Docker y CI. Lo común no se copia en cada servicio: llega en los paquetes `Stratum.ServiceDefaults.*`, así que mejorarlo o parchearlo es subir una versión. El objetivo final es un editor visual.

### Stratum Studio

`stratum studio --path <carpeta del sistema>` abre el editor en el navegador. El menú lateral tiene dos niveles:

- **Sistema:** Resumen (cifras y accesos rápidos), Servicios (crear, en cualquier carpeta, o añadir uno existente),
  Mapa de eventos, Ejecutar (Aspire) y Plantillas del equipo.
- **Servicio** (el que eliges en el selector): General (arquitectura y features), Entidades, Datos y migraciones,
  Mensajería (broker, eventos que publica y que escucha), Tu código, Código generado y Revisar y aplicar.

Nada se escribe en disco hasta que revisas los cambios (con su diff) y los aplicas.

**Migraciones desde el principio**: al aplicar las primeras entidades de un servicio, el Studio crea su migración
`Initial` (con `dotnet-ef`; si falta, te lo dice). Así la base de datos nace con migraciones y cada cambio posterior de
las entidades va en una migración nueva, revisada en **Datos y migraciones** (renombrados sin perder datos, aviso de lo
que borra). **Ejecutar sistema** crea antes la migración `Initial` de los servicios con entidades que aún no tienen
ninguna (sin ella, el primer arranque crearía las tablas directamente y los cambios posteriores no llegarían nunca a la
base de datos). Y si una base de datos se creó así en una ejecución anterior (tiene tablas y no tiene
`__EFMigrationsHistory`), no arranca a ciegas: avisa de que sus migraciones chocarían con esas tablas y ofrece borrarla
(datos de prueba) antes de ejecutar.

**Código del sistema** (menú Sistema) hace lo mismo con el AppHost (`AppHost.cs`, el realm de Keycloak) y el gateway
(`Program.cs`, `appsettings.json` con su proveedor de identidad o CORS, `wwwroot`).

**Tu código** es un explorador como el de Visual Studio, también con el Studio en otra máquina:

- **En su propia ventana** (0.69), como las trazas: **Abrir en ventana** en Tu código o en Código del sistema, o
  **Código en ventana** en el menú. El explorador y el editor ocupan toda la ventana (sin el menú del Studio). **Cada
  carpeta tiene su ventana** (0.69.1): abrir el código de otro servicio abre otra, y volver a abrir el de uno que ya la
  tiene solo la trae al frente, sin recargarla (sus pestañas y lo que no has guardado siguen ahí). Arriba, «Abrir» lleva
  a la ventana de otra carpeta: cualquier servicio, el AppHost o el gateway. Lo que guardas ahí lo ves en el Studio, y al
  volver a una ventana recarga los archivos que cambió la otra.

- **Árbol**: los proyectos (cada carpeta con su `.csproj`), sus carpetas y archivos, con un icono por tipo. Los `*.g.cs`
  de Stratum salen dentro de su mitad (`Order.cs` › `Order.g.cs`) y, los sueltos, con el botón **Mostrar los archivos
  de Stratum**; se abren solo para leer (🔒), igual que el `stratum.json`. `bin`/`obj` no salen. Arriba, un buscador
  que abre las carpetas donde hay coincidencias.
- **Acciones** (barra, clic derecho o `⋯`): archivo nuevo, carpeta nueva, compilar, ejecutar las pruebas (en un proyecto
  de pruebas), renombrar (F2), duplicar, eliminar (Supr), copiar la ruta, abrir en el IDE, editar el `.csproj`.
- **Archivo nuevo** con plantilla: clase, interfaz, record, enum, handler de un evento, endpoints, peticiones `.http`,
  JSON o vacío; con el namespace de su proyecto y carpeta, y una vista previa antes de crearlo.
- **Pestañas** sobre el editor: un clic abre en vista previa (cursiva, la reemplaza el siguiente), doble clic o Intro
  la deja abierta; ● si tiene cambios sin guardar, y al cerrarla pregunta si guardarlos. Si sales de la página con
  cambios, se recuperan al volver.
- **Errores**: los de la última compilación y los de IntelliSense, con el número en cada archivo, carpeta y proyecto, y
  la **Lista de errores** debajo del editor (de este archivo o de todos; un clic lleva a la línea).
- **Teclado**: flechas (← → pliegan y despliegan), Intro abre, Espacio la vista previa, F2, Supr, Mayús+F10 el menú, y
  escribir salta al archivo que empieza así.
- **Protecciones**: lo de Stratum (`*.g.cs`, `stratum.json`) no se renombra ni se borra, ni una carpeta que lo tenga,
  ni un proyecto (la solución lo incluye: desde tu IDE), ni nada fuera de la carpeta del servicio. Tu mitad de una
  clase generada (`Order.cs`) pide confirmación: Stratum la busca con ese nombre. Borrar siempre pregunta.

Guardar (o Ctrl+S) escribe el archivo respetando sus saltos de línea y su BOM. Compilar guarda antes lo que tengas sin
guardar. Si cambias un archivo en tu IDE, al volver al Studio se ve como está (si no tenías cambios en él).

El editor es Monaco, el de VS Code, incluido en el Studio (funciona sin internet): colores por lenguaje (C#, JSON,
YAML, XML, Razor, SQL, PowerShell…), Ctrl+F para buscar y reemplazar, varios cursores, plegar bloques y Ctrl+S para
guardar; cada pestaña conserva su deshacer y su posición. **Compilar** marca los errores y avisos de la compilación en
sus líneas (subrayados y en la Lista de errores).

Y en los `.cs`, **IntelliSense** (Roslyn, el compilador de C#, dentro del Studio):

- **Sugerencias**: al escribir `.` salen los miembros de lo que hay delante (de tu código, de los otros proyectos del
  servicio, de .NET y de los paquetes, con los métodos de extensión), y Ctrl+Espacio sugiere lo que se ve desde ahí:
  variables, miembros, tipos y palabras clave; también dentro de `new Pedido { … }` (lo que falta por dar),
  `[Atributo]` y `using`. Con su firma y su documentación al lado.
- **Ratón encima**: la firma y la documentación (`<summary>`, lo que devuelve, las excepciones).
- **Parámetros**: al abrir `(` en una llamada, las sobrecargas con el parámetro en el que estás.
- **Errores mientras escribes**: los del compilador, subrayados al momento, sin guardar ni compilar. Los de los
  analizadores (CA…) siguen viniendo de **Compilar**.
- Si faltan paquetes en tu equipo (alguien vació la caché de NuGet), el editor los restaura solo (1.3); si no puede
  descargarlos, dice cuál y por qué.

Lee el proyecto como lo compila `dotnet build` (sus referencias, sus `using` implícitos, sus generadores de código
como `[LoggerMessage]` o `[GeneratedRegex]`): la primera vez tarda unos segundos en prepararlo (`dotnet msbuild`,
sin compilar), y después responde al momento. Si el proyecto no se ha restaurado nunca, lo restaura.

Ctrl+Espacio también sugiere las plantillas de Stratum, que empiezan por `s`:

| Plantilla | Escribe |
|---|---|
| `sendpoints` | `MapCustomEndpoints(RouteGroupBuilder group)` con un endpoint |
| `sendpoint` | un endpoint (`Task<IResult>` con `CancellationToken`) |
| `shandler` | `HandleAsync` de lo que hace un servicio al recibir un evento |
| `sjob` | `RunAsync` de una tarea programada |
| `slog` | un log con `[LoggerMessage]` |
| `sfind` | buscar por id y devolver 404 si no está |
| `snotfound`, `sproblem` | devolver 404, o 400 con el motivo |

Para refactorizar, depurar o navegar por todo el código, el botón de abrir en tu IDE sigue al lado. Si el navegador no
puede cargar el editor, sale el cuadro de texto simple de antes.

```bash
stratum new Orders                 # servicio completo (vertical slice)
stratum new Orders --architecture clean-ddd   # Clean Architecture + DDD con eventos de dominio
stratum new Billing --auth         # + JWT, autenticado por defecto
stratum new Catalog --no-docker    # quita lo que no necesites
stratum new --from stratum.json        # regenera desde una definición
stratum new Orders --dry-run       # lista los archivos sin escribir nada
stratum upgrade                    # actualiza los paquetes Stratum.* de un servicio (o de todo el sistema) a la versión instalada

# Dentro de un servicio:
stratum add entity Product --props "Name:string, Price:decimal, Description:string?"
stratum add entity Invoice --props "Number:string, Total:decimal" --db sqlserver   # la primera entidad elige la BD
```

## Servicios de antes de la 0.22 (`Msg.*`, `msg.json`)

Hasta la 0.21 los paquetes se llamaban `Msg.*`, la definición `msg.json` y la carpeta del equipo `.msg`. Esos servicios se
siguen leyendo (Studio, mapa de eventos, AppHost), pero para cambiarlos hay que pasarlos antes a los nombres nuevos:

```bash
stratum upgrade --dry-run          # en la carpeta del sistema: qué cambia en cada servicio, sin escribir nada
stratum upgrade                    # o --path <servicio> para uno solo
```

- `msg.json` → `stratum.json`, `msg.workspace.json` → `stratum.workspace.json`, `.msg` → `.stratum`.
- En tu código: `using Msg.ServiceDefaults/Ddd/Messaging` → `Stratum.…`, `AddMsgWiring()` → `AddStratumWiring()`,
  `AddMsgServices()` en el AppHost y los demás métodos `AddMsg*`/`UseMsg*`/`MapMsg*` de los paquetes.
- Paquetes `Msg.*` → `Stratum.*`; los `.g.cs` (`MsgWiring.g.cs` → `StratumWiring.g.cs`) y el AppHost se generan de nuevo.
- No cambian, a propósito: las tablas `msg_outbox`/`msg_inbox` (tu base de datos sigue igual) ni las cabeceras de los
  mensajes (`msg-source`…), así que un servicio migrado y otro sin migrar se siguen entendiendo.
- Las plantillas del equipo aceptan `@msg:if` y `@stratum:if`.

## Arquitecturas

| | `vertical-slice` (por defecto) | `clean-ddd` |
| --- | --- | --- |
| Proyectos | `Api` | `Domain`, `Application`, `Infrastructure`, `Api` |
| Entidades | Clases con propiedades | Agregados (`AggregateRoot<Guid>`) con `Create`/`Update`/`Delete`, reglas en `Apply` y `DomainException` → 422 |
| Lógica | En el endpoint, con el `DbContext` | Commands y queries con sus handlers, que el endpoint recibe por DI (sin mediator) |
| Eventos | No hay | `XCreated`/`XUpdated`/`XDeleted`, publicados tras el commit por un interceptor de EF Core |
| Tests | Integración | Integración + tests de dominio sin base de datos |

Los bloques de construcción de DDD están en el paquete `Stratum.Ddd`, que no tiene dependencias, y los puede referenciar el proyecto Domain.
No usamos MediatR: desde la v13 tiene licencia dual (RPL-1.5 o comercial). Los handlers se registran con `AddStratumApplication()`.

### Workers: servicios sin API (`stratum new --worker`)

Un worker no tiene API pública ni entidades: **reacciona**. Escucha eventos de otros servicios (`stratum subscribe`),
guarda réplicas de sus entidades (`stratum replica add`) y ejecuta tareas programadas (`stratum job add`). Por ejemplo,
el servicio que manda los correos cuando se crea un pedido, o el que cada noche concilia pagos.

```bash
stratum new Mailer --worker                         # PostgreSQL; --db sqlserver o --db mongodb
stratum messaging on --broker kafka --path mailer
stratum subscribe orders Order.Created --path mailer
stratum job add SendDigest --every 1h --path mailer
```

- Sigue siendo un proceso ASP.NET: conserva `/health/live` y `/health/ready` (Aspire espera a que esté listo) y, en
  Development, los diagnósticos de Stratum (`/_stratum/messaging`, la carga de réplicas), que usa el Studio.
- Tiene **base de datos desde el principio**: su inbox (cada evento se procesa una vez), su outbox y sus réplicas
  sobreviven a un reinicio. Sus migraciones, como las de cualquier servicio (**Ejecutar sistema** crea la `Initial`).
- No tiene OpenAPI, Scalar, MCP ni autenticación (no hay API que proteger), y el gateway no lo publica.
- La estructura es la de vertical slice: `Events/`, `Replicas/` y `Jobs/` en `src/<Servicio>.Api` (el proyecto
  conserva el nombre `.Api`, como el resto de servicios).
- En el Studio: **Servicios → Crear un servicio → Tipo: Worker**.

### Tareas programadas (`stratum job`)

Código tuyo que se ejecuta en segundo plano cada intervalo, en cualquier servicio (es lo propio de un worker):

```bash
stratum job add SendDigest --every 1h      # 30s, 5m, 1h, 1d o combinados (1h30m); mínimo 5s
stratum job list
stratum job remove SendDigest              # tu Jobs/SendDigestJob.cs se queda si lo has cambiado
```

Stratum crea una vez `src/<Servicio>.Api/Jobs/SendDigestJob.cs` (tuyo) y registra la tarea en `Jobs/ScheduledJobs.g.cs`.
Cada ejecución tiene su propio scope (inyecta tu `DbContext`, un `HttpClient`, `IEventBus`…); nunca se solapan; si una
falla se registra (y su traza sale en rojo en Aspire) y la siguiente llega a su hora. En ejecución se cambian con
`Jobs:SendDigest:Every` (`"00:05:00"`) y se apagan con `Jobs:SendDigest:Enabled = false`. El que las ejecuta
(`IScheduledJob`, `AddScheduledJob`) está en `StratumKit.ServiceDefaults`. En el Studio: **General → Tareas programadas**.

## `stratum studio`

```bash
stratum studio                       # en la carpeta que contiene tus servicios (o --path <carpeta>)
```

Abre el editor visual en `http://localhost:5150`. Usa el mismo motor que la CLI, así que lo que ves es lo que se genera:

- **Sistema**: tus servicios, crear uno nuevo y generar o actualizar el AppHost de Aspire.
- **Servicio**: arquitectura, features y base de datos, con vista previa en vivo de `Program.cs`, el árbol de archivos y `stratum.json`.
- **Entidades**: propiedades, operaciones del agregado (Clean + DDD), enumerados y tipos de elemento, en tablas de lectura.
  **+ Añadir…** o **✎** abre una ventana flotante (se mueve arrastrando su título) donde lo configuras con su vista previa;
  **Guardar y cerrar** lo pasa a los cambios pendientes y **Cerrar** (o Esc) lo descarta. Desde la ventana de una propiedad
  puedes crear el enumerado o el tipo de elemento que te falte, y queda elegido. A la derecha, el código generado de cada capa.
- **Especificación** (del servicio y del sistema): `docs/` con la especificación, el contexto y las historias de usuario.
- **Aplicar cambios**: qué archivos se crean, cuáles se regeneran y cuáles se completan, con el diff de cada uno. Nunca se sobrescribe un archivo tuyo.
- **Ejecutar sistema** (en Sistema): genera o actualiza el AppHost y lo arranca con Aspire. Muestra la salida en vivo, el enlace al
  dashboard y los de Scalar y health de cada servicio. Avisa si falta Docker; al cerrar el Studio se detiene todo.
- **Migraciones** (en Servicio): lista las migraciones y crea la siguiente con un nombre sugerido (`Initial`, `AddProduct`…),
  con los proyectos correctos según la arquitectura. Si falta `dotnet-ef`, ofrece instalarlo.

**El menú (0.84)**: arriba, un buscador (**Ctrl K**) que salta a cualquier pantalla o abre un servicio por su nombre (Intro
va al primero, Esc lo limpia), y la tarjeta del sistema con su estado. Las secciones del sistema (**Sistema**, **Ejecutar y
entregar**, **Código**) se pliegan; la de la pantalla abierta siempre se ve. El servicio abierto va en su propio bloque, con
el selector y **Revisar y aplicar** a la vista. El botón junto al logo pliega el menú a solo iconos.

**Pestañas (0.84)**: **Ejecutar** tiene arriba, fijos al hacer scroll, el estado del sistema y sus acciones (ejecutar,
detener, dashboard, trazas), y debajo las pestañas Ejecución, Gateway y acceso, Topología, Despliegue, Compilar y tests y
Asistentes de IA. **Servicios**: En el sistema (una tabla), Crear servicio, Desde OpenAPI y De otra carpeta. Un enlace abre
una pestaña: `run?tab=gateway`, `services?tab=create`. En el **Mapa de eventos**, la tabla muestra unas 10 filas y el resto
se desplaza dentro, con la cabecera fija, y se filtra por texto, por servicio o por los que tienen problemas o no tienen oyentes.

**Idioma**: español o inglés, en **Ajustes**, abajo a la izquierda (**Idioma / Language**). Cambia al momento sin perder lo que tengas sin
aplicar y se recuerda para la próxima vez; la primera vez se usa el idioma del sistema. `STRATUM_STUDIO_LANGUAGE=es|en`
lo fija (útil en scripts). Se traduce el Studio y el diseñador de eventos; los mensajes del motor (errores del modelo,
avisos de los planes y de las migraciones), la CLI y la documentación generada (`stratum spec`) siguen en español.

En un servicio que ya existe solo se pueden añadir entidades: las existentes, la arquitectura y las features ya son código tuyo.
Opciones: `--port`, `--no-browser` y `--package-source` (igual que en `stratum new`).

### Versiones de los paquetes Stratum.*

Cada servicio fija la versión de sus paquetes `Stratum.*` en `Directory.Packages.props`. Al aplicar cualquier cambio con una
versión nueva de Stratum, todos pasan a esa versión (el código generado va con sus paquetes, y mezclar versiones rompe la
restauración). Si un servicio se queda con paquetes de otra versión, el Studio lo avisa en **Servicios**, **Compilar y probar**
y **Ejecutar**, con el botón **Actualizar paquetes** (lo mismo que `stratum upgrade`: solo cambia `Directory.Packages.props` y
`stratumVersion`).


### Versiones nuevas de Stratum

El Studio comprueba en nuget.org si hay una versión nueva de Stratum (como mucho cada hora, o al momento con **Buscar
actualizaciones**, junto a la versión; sin conexión no dice nada) y lo avisa en el menú lateral con el botón **Actualizar Stratum**: el Studio se cierra, se instala la versión nueva
(`dotnet tool update`) y se vuelve a abrir en la misma dirección; la página se recarga sola. En Windows lo hace en una
ventana propia, donde se ve qué pasa. `stratum studio` lo avisa también al arrancar.

```bash
stratum update          # ¿hay una versión nueva?
stratum update --yes    # la instala (cuando se cierra este proceso)
```

- Antes, cierra los otros Stratum abiertos (`stratum ps` los enseña; el Studio trae un botón para cerrarlos): bloquean sus archivos y la
  actualización fallaría (la ventana lo explica y dice el comando para repetirla).
- Después, el Studio avisa de los servicios con paquetes `StratumKit.*` anteriores y los pone al día con su botón
  (como `stratum upgrade`).
- Un Stratum compilado desde su código (no instalado como herramienta de .NET) se actualiza con `git pull`.
- `STRATUM_NO_UPDATE_CHECK=1` lo desactiva.

### Qué tiene Stratum en marcha

Al cerrar el Studio (Ctrl+C, la ventana, o si se cae) se cierra todo lo que abrió: el sistema, las compilaciones, las
pruebas. No toca tu editor ni el navegador. El servidor MCP termina cuando se cierra el asistente
que lo abrió.

```bash
stratum ps               # Studios, servidores MCP y lo que han arrancado, con su PID
stratum stop 52908       # cierra uno, con lo que arrancó
stratum stop --left      # solo lo que quedó suelto de una sesión anterior
stratum stop --all       # todo
```

Solo se cierra lo que Stratum anotó al arrancarlo (`~/.stratum/processes`), nunca otros procesos de .NET. En Windows, si
el Studio se cierra de golpe, el sistema operativo cierra lo que abrió; en Linux y macOS puede quedar algo en marcha, y
el Studio lo avisa al abrirse, con un botón para cerrarlo.

## Plantillas del equipo (`.stratum`)

Stratum trae sus convenciones, pero las que mandan son las de tu equipo. Pon una carpeta `.stratum` en la raíz de tu repo
(o de tu carpeta de servicios) y haz commit. `stratum new`, `stratum add entity` y `stratum studio` la encuentran subiendo de carpeta:

```bash
stratum templates list                                            # plantillas de Stratum y del equipo
stratum templates eject service/src/__Service__.Api/Program.cs     # copia una a .stratum/templates para editarla
stratum templates eject entity-clean                               # o un set entero
```

| En `.stratum/templates/<set>/…` | Efecto |
| --- | --- |
| Misma ruta que una plantilla de Stratum | La sustituye |
| Ruta nueva (p. ej. `service/CODEOWNERS`) | Se añade a lo que genera Stratum |
| Archivo vacío | Esa plantilla no se genera (p. ej. `service/Dockerfile`) |

Sets: `service`, `entity` (vertical slice), `entity-clean` y `entity-tests`. Las plantillas usan los tokens y las
condiciones de Stratum (`{{Service}}`, `{{Entity}}`, `@stratum:if auth`…). Además, `.stratum/config.json` define tokens propios:

```json
{ "tokens": { "Company": "Acme" } }
```

Con eso, `{{Company}}` sirve en cualquier plantilla. Los tokens de Stratum no se pueden redefinir. Un error en una plantilla
del equipo indica el archivo y la línea. El Studio muestra qué plantillas del equipo están activas y las usa en la vista previa.

## Trabajar en equipo: fusionar ramas (`stratum merge`) (0.71)

Varios desarrolladores pueden cambiar el mismo servicio en ramas distintas. Al fusionarlas, git compara líneas y choca
aunque los cambios no se pisen: dos entidades nuevas se añaden al final de la misma lista en `stratum.json`, y todo el
código generado de ese servicio (`.g.cs`), el AppHost y la `.slnx` salen en conflicto. Después de un `git merge`,
`git rebase` o `git cherry-pick` con conflictos:

```bash
git merge luis              # CONFLICT en stratum.json, *.g.cs, Shop.AppHost...
stratum merge               # resuelve lo que Stratum sabe rehacer y lo añade a git
dotnet build && dotnet test
git commit                  # (o git rebase --continue)
```

- **Los modelos se fusionan por significado, no por líneas**: entidades, propiedades, enumerados, tipos, operaciones,
  suscripciones y réplicas se emparejan por su nombre. Lo que solo cambió una rama se toma de ella. Una propiedad que una
  rama renombra (`--rename`) y la otra cambia (por ejemplo, la hace opcional) queda renombrada y cambiada. También se
  revisan los `stratum.json` que git fusionó por líneas sin conflicto.
- **Solo para si las dos ramas cambian lo mismo de forma distinta** (el tipo de la misma propiedad, por ejemplo). Te dice
  qué y dónde (`entities[Product].properties[Price].type: HEAD "int" · lo que entra "long"`). Decide con
  `--prefer ours` (lo de HEAD) o `--prefer theirs` (lo que entra), o edita el `stratum.json` y vuelve a ejecutarlo.
- **El código generado sale del modelo fusionado**: todos los `.g.cs` del servicio, también los que git fusionó por
  líneas. Los otros archivos que genera Stratum se regeneran si ninguna rama los tocó a mano. El `.csproj` y
  `Directory.Packages.props` conservan los paquetes y referencias de las dos ramas.
- **El sistema** (AppHost, `.slnx`, gateway, backoffice) se regenera con `stratum aspire` cuando sus servicios están
  resueltos. Los JSON (el realm de Keycloak, `appsettings`) se fusionan también por significado.
- **Migraciones de EF Core**: si las dos ramas traen una migración, su `ModelSnapshot` choca. Stratum lo rehace desde el
  modelo fusionado (crea una migración temporal con `dotnet ef`, se queda su snapshot y la borra) y se quedan las
  migraciones de las dos ramas. Hace falta `dotnet-ef` (`dotnet tool install --global dotnet-ef`); con `--no-migrations`
  te dice cómo hacerlo a mano. Si las dos migraciones se llaman igual, te pide renombrar una.
- **Lo que queda es tuyo**: tu código (las clases `partial`, los handlers) y los archivos generados que editaste a mano en
  las dos ramas. Los lista con el motivo y no los toca.
- `--dry-run` cuenta lo que haría sin cambiar nada. Sale con código 1 si queda algo por resolver.
- En el **Studio**, un aviso arriba (“Git: merge con N archivos en conflicto”) con **Resolver con Stratum** y, si los
  modelos chocan, **Quedarme con lo de HEAD** / **Quedarme con lo que entra**. Asistentes de IA: `resolve_merge`.

### Hooks de git: lo generado sigue a su modelo tras cada fusión (0.83)

Git fusiona `stratum.json` y los `.g.cs` línea a línea. Si no hay conflicto, `stratum merge` no entra en juego, y el
resultado puede no casar: el modelo con los campos de una rama y el código generado de la otra. Lo encontraba el CI
(`stratum verify`). Con los hooks lo ves antes:

```bash
stratum github hooks        # escribe .githooks/ (haz commit) y apunta git a ellos en esta copia
```

- **Tras un `git merge`, un `git pull` o un `git rebase`**: comprueba lo generado (`stratum verify`) y, si no casa con
  el modelo fusionado, lo regenera (`stratum verify --fix`) y te dice que revises y hagas commit. Si hay `.g.cs`
  editados a mano, no los toca: te lo dice.
- **Antes de un `git push`**: si lo generado no casa, para el push (el CI fallaría). Para subir igualmente:
  `git push --no-verify`.
- Sin `stratum` instalado, o con un servicio de otra versión de Stratum (`stratum verify` sale con código 2), no hacen
  nada: lo comprueba el CI con la versión de cada servicio.
- `stratum github publish` los añade y `stratum github clone` los activa (lo de git, `core.hooksPath`, es de cada
  copia y no viaja). En una copia hecha con `git clone`: `stratum github hooks`. Para dejar de usarlos:
  `stratum github hooks off`.
- Si el repositorio ya usa sus propios hooks (otro `core.hooksPath`, o un archivo tuyo con ese nombre), no los cambia:
  copia lo de `.githooks/` a los tuyos.
- Los conflictos en lo generado de un pull request, en local con `stratum merge` (fusiona los modelos por significado y
  regenera), no con el botón de GitHub: allí se resuelven como texto.

## Comprobar el código generado (`stratum verify`) (0.72)

El código generado (`*.g.cs`, y en el sistema `StratumServices.g.cs`, el gateway y el backoffice) tiene que ser
exactamente el que generan los modelos. Si no, el próximo cambio pisa algo o el repositorio no dice la verdad.

```bash
stratum verify              # el servicio, o el sistema entero desde su carpeta (código 1 si algo no corresponde; 2 si solo es otra versión de Stratum)
stratum verify --fix        # regenera lo que no corresponde
```

Avisa de cuatro cosas:
- **Un `.g.cs` editado a mano**: el próximo cambio lo pisará. Lleva ese código a la clase `partial` o al modelo.
- **Un `stratum.json` cambiado sin regenerar**: el código no corresponde al modelo.
- **Lo que sobra**: archivos generados de algo que el modelo ya no tiene.
- **El sistema desactualizado**: falta un `stratum aspire` tras cambiar un servicio.

Cada versión de Stratum genera su código, así que un servicio se verifica con la versión que lo generó (su
`stratumVersion`). Con otra, `verify` te lo dice en vez de listar diferencias de plantilla.

**En los pull requests**:
- El `ci.yml` de cada servicio, y el workflow de cada servicio en el repositorio del sistema, instalan esa versión
  (`StratumKit.Cli`) y ejecutan `stratum verify` antes de compilar.
- El workflow del sistema ejecuta además `stratum events check`: ningún cambio rompe un evento que escucha otro servicio.
  Y en cada pull request, frente a su rama base (lo desplegado), `events check --against` y `migration check --against`
  (0.82, ver [Compatibilidad entre versiones](#compatibilidad-entre-versiones-082)): avisan sin bloquear.
- El `.gitattributes` (del servicio y del sistema) marca lo generado (`*.g.*`, los `Designer.cs` y el snapshot de las
  migraciones) como `linguist-generated`. GitHub lo pliega en la revisión y se ve lo que importa: el modelo y tu código.
- Los servicios que ya tienes reciben el `.gitattributes` con el próximo cambio que apliques, y los workflows del
  sistema con `stratum github`. El `ci.yml` de un servicio es tuyo: copia el paso «Generated code» de uno nuevo.

Asistentes de IA: `verify_generated`.

## Responsables y plan del cambio en cada PR (`stratum owners`, `stratum diff`) (0.75)

```bash
stratum owners set @acme/pedidos ana@acme.com --path orders   # responsables de un servicio
stratum owners set @acme/plataforma --system                  # los del sistema (AppHost, gateway, backoffice, el resto)
stratum owners                                                # quién es responsable de qué
stratum diff                    # qué cambia tu rama en los modelos respecto a origin/main (o --base <rama>)
stratum diff --markdown         # lo mismo, para un comentario de PR; --fail-on-breaking: código 1 si rompe algo
```

**Responsables.** Se guardan en el `stratum.json` del servicio (`service.owners`) y en `stratum.workspace.json` los
del sistema. Stratum escribe con ellos `.github/CODEOWNERS`: el del sistema (`* @acme/plataforma` y una línea
`/orders/ …` por servicio) y el de cada servicio, que le sirve si tiene repositorio propio. GitHub pide su revisión en
cada pull request que toca su carpeta. Stratum solo reescribe su bloque del archivo; lo que añadas después del bloque
es tuyo y manda sobre él. En el Studio: **Servicio → Responsables**; en MCP: `set_owners`.

**Plan del cambio.** `stratum diff` compara el modelo de cada servicio con el de la rama base de git (lo confirmado y
lo que no) y lo cuenta como lo lee quien revisa:
- entidades, propiedades, operaciones, enumerados, tipos, ciclo de vida, features, suscripciones, réplicas y jobs que
  se añaden, quitan o cambian;
- lo que **rompe la API** (💥): una propiedad o una operación que se quita, un tipo que cambia, un texto obligatorio
  nuevo; y los **eventos** que escuchan otros servicios y se rompen (como `stratum events check`);
- lo que cambia la **base de datos** (🗄️) y, si el servicio usa migraciones y la rama no trae ninguna, el aviso;
- quién revisa cada servicio (sus responsables, o los del sistema).

El CI lo comenta en cada pull request: el workflow del sistema (y el `ci.yml` de un servicio nuevo) tiene un job
`plan` que ejecuta `stratum diff --markdown` contra la rama base y deja **un** comentario, que edita en cada push
(también queda en el resumen del job). Los servicios que ya tienes lo reciben con `stratum github` (workflows del
sistema); el `ci.yml` de un servicio es tuyo: copia el job `plan` de uno nuevo. En MCP: `change_plan`.

## `stratum aspire`

En la carpeta que contiene tus servicios:

```bash
stratum aspire --name Shop     # genera Shop.AppHost, Shop.slnx y .aspire/settings.json
aspire run                 # o: dotnet run --project Shop.AppHost  (requiere Docker o Podman)
```

- Un recurso por servicio, con health check en `/health/ready`.
- PostgreSQL y/o SQL Server según la base de datos de cada servicio (volúmenes persistentes), con su cadena de conexión
  inyectada como `ConnectionStrings__Database` y `Database__MigrateOnStartup=true`: aplica las migraciones al arrancar
  o, si aún no hay ninguna, crea el esquema.
- La telemetría aparece sola en el dashboard: Aspire pasa `OTEL_EXPORTER_OTLP_ENDPOINT` y `AddStratumOpenTelemetry()` la usa.
- Enlace directo a Scalar en el dashboard para cada servicio con OpenAPI.
- Service discovery: en `AppHost.cs`, `services.Billing.WithReference(services.Orders)` y Billing llama a `http://orders`.
- `StratumServices.g.cs` y la `.slnx` se regeneran en cada `stratum aspire`; `AppHost.cs` es tuyo. Volver a ejecutarlo incorpora los servicios nuevos.

AppHost en Aspire 13.6.5 (la línea validada con .NET 10). Para pasar a Aspire 17: `aspire update`.

### Desplegar el sistema (`stratum deploy`)

Opcional. El sistema puede desplegarse con Docker Compose, en Azure Container Apps o en los dos: Stratum prepara el
AppHost y `aspire deploy` (el CLI de Aspire) hace el resto con los mismos servicios, bases de datos y broker que en local.

```bash
stratum deploy add docker        # Docker Compose
stratum deploy add azure         # Azure Container Apps
stratum deploy                   # qué destinos tiene y cómo desplegar
stratum deploy remove docker
```

| Destino | Qué se despliega | Cómo |
| --- | --- | --- |
| Docker Compose | Los servicios (imágenes de .NET), PostgreSQL / SQL Server y Kafka como contenedores, con volúmenes. | `aspire deploy` hace `docker compose up` en esa máquina; `aspire publish -o deploy/docker` genera solo `docker-compose.yaml` y `.env` para otro servidor. |
| Azure Container Apps | Cada servicio en Container Apps, **Azure Database for PostgreSQL** (flexible server, con usuario y contraseña) o **Azure SQL**, **Azure Service Bus** real (los servicios entran con su identidad administrada) y Kafka como contenedor. | `az login` y `aspire deploy`: pide suscripción, región y contraseñas, crea los recursos y despliega. |

- Con los dos destinos, la variable `STRATUM_DEPLOY` elige: `$env:STRATUM_DEPLOY = "azure"` antes de `aspire deploy`.
  Con uno solo, no hace falta.
- `aspire run` no cambia: en local todo sigue en contenedores.
- Docker Compose no admite Azure Service Bus (su emulador es solo para desarrollo): usa Kafka o despliega en Azure.
- En Azure, Kafka corre en un contenedor sin disco persistente: para producción en Azure, mejor Service Bus.
- Los servicios aplican sus migraciones al arrancar, como en local. Se guarda en el AppHost (`<StratumDeploy>` del
  `.csproj`) y lo respeta cada `stratum aspire`. En el Studio: **Ejecutar → Despliegue**. Asistentes de IA: `set_deploy`.
- Con backoffice, `aspire deploy` (y `aspire publish`) lo compila antes de hacer la imagen del gateway (`npm ci` y
  `npm run build`): en la máquina que despliega hace falta Node.js 22+.

#### En un servidor tuyo (`--public-url`)

Para llevar el sistema entero a un VPS o una máquina virtual con Linux y Docker (Contabo, Hetzner, OVH, Oracle Cloud...),
con una dirección pública y HTTPS:

```bash
stratum deploy add docker --public-url https://1-2-3-4.sslip.io   # o https://tienda.midominio.com
stratum deploy url https://tienda.midominio.com                  # cambiarla
stratum deploy url none                                          # quitarla (Docker Compose sin más)
```

| En el servidor | Cómo queda |
| --- | --- |
| Puerta pública | **Caddy**, solo en los puertos 80 y 443: pide y renueva el certificado HTTPS (Let's Encrypt) de la dirección, pasa http a https y manda todo al gateway. Su configuración es tuya: `<Sistema>.AppHost/Deploy/Caddyfile`. |
| Identidad | Con `stratum identity keycloak`, Keycloak va con el sistema en `https://<dirección>/auth`, con tu realm (`Realms/<sistema>.json`) cambiado para el servidor: los clientes solo vuelven a la dirección pública, HTTPS obligatorio, el cliente de los escenarios apagado, y el secreto del gateway y las contraseñas de los usuarios **propios del servidor**. Los clientes de los servicios que leen de otros (1.6) se crean también en un Keycloak que ya estaba en marcha: lo hace el despliegue desde GitHub; si despliegas a mano, `bash <Sistema>.AppHost/.deploy/clients.sh` con el sistema en marcha. |
| Contraseñas | Se crean en el primer despliegue en `<Sistema>.AppHost/.deploy/secrets.json` (fuera de git, solo legible por ti): `keycloak-admin` (consola en `/auth/admin`, usuario `admin`), `gateway-client` y `user-<nombre>` para cada usuario del realm (`user-demo`). Conserva esa carpeta: Keycloak importa el realm solo la primera vez. |
| Backoffice | Compilado al desplegar y servido por el gateway en `/backoffice/`. |
| El resto de puertos | Solo en el propio servidor (`127.0.0.1`): Docker abre los puertos que publica saltándose el cortafuegos (ufw). El dashboard de Aspire, con un túnel: `ssh -L 18888:localhost:18888 usuario@servidor` y `http://localhost:18888` (su token de acceso sale en el log de su contenedor: `docker logs` del `*-dashboard`). |
| Reinicios | Cada contenedor vuelve solo si el servidor se reinicia. |

- La dirección tiene que ser `https://` con un **nombre** (Let's Encrypt no da certificados a una IP) y sin puerto. Sin
  dominio propio, [sslip.io](https://sslip.io) apunta `1-2-3-4.sslip.io` a la IP 1.2.3.4.
- La variable `STRATUM_PUBLIC_URL` la cambia en un despliegue concreto sin tocar el AppHost.
- Keycloak guarda sus datos en un archivo de su volumen (`KC_DB=dev-file`): suficiente para pruebas y pocos usuarios;
  para producción, una base de datos (`KC_DB=postgres` y compañía en `AppHost.cs`).

Preparar el servidor (Ubuntu 24.04, una vez):

```bash
apt update && apt -y upgrade
adduser stratum && usermod -aG sudo stratum
ufw allow OpenSSH && ufw allow 80/tcp && ufw allow 443/tcp && ufw enable
curl -fsSL https://get.docker.com | sh && usermod -aG docker stratum
# Como stratum: .NET 10 SDK, CLI de Aspire y Node.js 22
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
echo 'export DOTNET_ROOT=$HOME/.dotnet PATH=$PATH:$HOME/.dotnet:$HOME/.dotnet/tools' >> ~/.bashrc && source ~/.bashrc
curl -sSL https://aspire.dev/install.sh | bash
curl -fsSL https://deb.nodesource.com/setup_22.x | sudo -E bash - && sudo apt -y install nodejs
```

Y desplegar (la primera vez y cada vez que cambie):

```bash
git clone <tu repositorio> && cd <tu repositorio>     # después: git pull
aspire deploy                                        # imágenes, backoffice y docker compose up en el servidor
```

En el Studio: **Ejecutar → Despliegue → Dirección pública del servidor**. Asistentes de IA: `set_deploy` con `public_url`.

#### Desde GitHub, solo (`stratum deploy github`)

Opcional, y solo para un servidor Linux (0.98). En vez de entrar en el servidor a hacer `git pull` y `aspire deploy`, lo
hace GitHub Actions. En el Studio: **Despliegue**, debajo de GitHub.

```bash
stratum deploy github                 # qué falta, y los últimos despliegues
stratum deploy github on              # con cada cambio de main que pase los tests
stratum deploy github on --manual     # solo cuando tú lo pidas
stratum deploy github now             # desplegar lo que hay en main
stratum deploy github now a1b2c3d     # volver a una versión (un commit o una etiqueta)
stratum deploy github off
```

Qué hace en cada despliegue:

1. Pasa los tests de todos los servicios y compila el AppHost. Si algo falla, el servidor no se toca.
2. Envía el código al servidor por SSH, sin dependencias ni imágenes: se compila allí.
3. En el servidor, `aspire deploy`. Después comprueba que los contenedores siguen en marcha y que
   `https://<dirección>/health/ready` responde.
4. Si no funciona en 5 minutos, vuelve a la versión que había y el despliegue sale como fallido en GitHub.

- **Necesita:** `stratum deploy add docker` (mejor con `--public-url`) y el sistema entero en **un solo repositorio**.
- **Se prepara una vez:** `stratum deploy github on` y la pantalla del Studio dan los comandos, listos para copiar: el
  usuario `stratum` del servidor, una llave SSH solo para desplegar y lo que se guarda en GitHub.
- **La llave no pasa por Stratum:** va de tu equipo a los secretos del repositorio (`DEPLOY_SSH_KEY`). El servidor, el usuario
  y su identidad son variables: `DEPLOY_HOST`, `DEPLOY_USER`, `DEPLOY_KNOWN_HOSTS` y, si no es el 22, `DEPLOY_PORT`.
- **Quien pueda cambiar `main` puede desplegar**, y el usuario `stratum` puede usar Docker, que equivale a administrar el
  servidor. Protege `main` y no uses ese servidor para otras cosas.
- **Las bases de datos no vuelven atrás.** Volver a una versión cambia el código; las migraciones aplicadas se quedan. Por
  eso, con las [copias de seguridad](#copias-de-seguridad-en-el-servidor-stratum-deploy-backups-on) activadas, se hace una
  justo antes de cada despliegue.
- **Dónde está en el servidor:** `~/stratum/<Sistema>`: `app` (el código y `.deploy` con las contraseñas), `versions` (las 5
  últimas) y `logs` (el registro completo de los 20 últimos despliegues).
- **Si ya desplegabas a mano** en ese servidor desde otra carpeta, para antes ese sistema: los dos usarían los puertos 80 y 443.
  El nuevo puede empezar con contraseñas y volúmenes propios (dependen de la carpeta): haz antes una copia de los datos.
- Los archivos son `.github/workflows/deploy.yml` y `.github/deploy/server.sh`. Stratum los mantiene al día al subir cambios;
  quita la marca de la primera línea del workflow y será tuyo.

#### Copias de seguridad en el servidor (`stratum deploy backups on`)

```bash
stratum deploy backups on                                 # 14 días, en el servidor
stratum deploy backups on --keep 30 --copy-to fuera:copias/tienda   # y también fuera de él
stratum deploy backups                                    # cómo están y los comandos
stratum deploy backups off
```

Con el siguiente despliegue, el servidor lleva un contenedor más (`backups`), con el mismo PostgreSQL del sistema (1.3):

- **Cuándo:** cada noche a las 03:00 UTC, **antes de cada despliegue** desde GitHub y al arrancar si no hay ninguna reciente.
- **Qué copia:** todas las bases de datos PostgreSQL y los usuarios de Keycloak. No copia SQL Server, los mensajes de Kafka, los
  paneles de Grafana ni `.deploy/secrets.json`: guarda ese archivo tú, en un gestor de contraseñas.
- **Una copia que no se puede restaurar no cuenta:** cada una se restaura en una base de datos de prueba, que se borra después. Si
  falla, no sustituye a la anterior.
- **Dónde:** `<Sistema>.AppHost/.deploy/backups` en el servidor (nunca en git), una carpeta por copia y `latest`. Se borran a los
  días que digas, pero nunca las tres últimas.
- **Fuera del servidor:** con `--copy-to <nombre>:<carpeta>`, otro contenedor sube cada copia con
  [rclone](https://rclone.org) (Google Drive, OneDrive, S3, Backblaze, SFTP…). El destino y sus claves se configuran una vez en el
  servidor (`rclone config`) y se quedan allí, en `.deploy/rclone`: Stratum no los ve. **Sin esto, si se pierde el servidor se
  pierden también las copias.** Los datos son de tus usuarios: si el destino no es solo tuyo, cífralos con un destino `crypt`.
- **Si algo falla, te enteras:** con el despliegue desde GitHub, un workflow (`backups.yml`) las mira cada mañana. Si falta la de esa
  noche, falló o no salió del servidor, el workflow falla y GitHub te escribe.

En el servidor:

```bash
backup() { docker exec $(docker ps -qf label=com.docker.compose.service=backups) backup "$@"; }
backup status                                  # la última, y qué falla si algo falla
backup now                                     # una ahora
backup list                                    # todas
backup check 2026-12-27_030000                 # volver a probar una
backup restore bookings-db                     # la última; o backup restore bookings-db 2026-12-27_030000
```

Restaurar **no borra lo que hay**: la base de datos actual queda con otro nombre (`bookings-db_before_restore_…`) y los servicios
se vuelven a conectar solos. Cada base de datos vuelve a su momento por separado: si restauras una, puede que otro servicio sepa
cosas que ella ya no. Cuando compruebes que todo está bien, borra la antigua (`dropdb`), porque ocupa sitio.

Para recuperar los usuarios de Keycloak (`keycloak.tar.gz` de la copia), con el sistema en marcha, desde la carpeta de la copia:

```bash
k=$(docker ps -qf label=com.docker.compose.service=keycloak); docker stop $k
docker run --rm --volumes-from $k -v "$PWD:/copia:ro" alpine tar -xzf /copia/keycloak.tar.gz -C /opt/keycloak/data
docker start $k
```

En el Studio: **Despliegue → Copias de seguridad**. Asistentes de IA: `set_deploy` con `backups`.

#### Monitorización en el servidor (`stratum deploy monitoring on`)

```bash
stratum deploy monitoring on     # off para quitarla
```

Con el siguiente `aspire deploy`, el servidor lleva **Grafana** en `https://<dirección>/grafana` (imagen
[`grafana/otel-lgtm`](https://github.com/grafana/docker-otel-lgtm): Grafana con Prometheus, Loki y Tempo):

- **Qué recibe:** las métricas, los logs y las trazas de todos los servicios y del gateway (OpenTelemetry), guardados
  **15 días** en su volumen. Su colector se los pasa también al dashboard de Aspire, que sigue funcionando igual.
- **Qué trae hecho:** la página de inicio es el panel del sistema (`<Sistema> · servicios`): peticiones por segundo,
  errores 5xx, latencia p95 y memoria de cada servicio, y los eventos de integración enviados y procesados por resultado.
  En **Explore** buscas logs (Loki) y trazas (Tempo), y de un log saltas a su traza. *RED Metrics* detalla un servicio.
- **Acceso:** usuario `admin`, contraseña `grafana-admin` de `.deploy/secrets.json` en el servidor. Sin acceso anónimo.
- **Alertas:** en Grafana, *Alerting → Contact points* (correo, Telegram, Slack…) y *Alert rules* sobre las consultas del
  panel, por ejemplo errores 5xx por encima del 5 % durante 5 minutos.
- El panel del sistema lo regenera Stratum (`Deploy/grafana`); los tuyos, hazlos en Grafana (se guardan en su volumen).
- Ocupa alrededor de 1–1,5 GB de memoria.
- Un Caddyfile de 0.78 que no hayas tocado se pone al día solo con la ruta `/grafana`. Si lo has cambiado, Stratum te
  dice las dos líneas que añadir.

En el Studio: **Ejecutar → Despliegue → Monitorización con Grafana**. Asistentes de IA: `set_deploy` con `monitoring`.

### Gateway para el frontend (`stratum gateway`)

Opcional. Un único punto de entrada (YARP) delante de todos los servicios: el frontend solo habla con él, y desplegado
es la única dirección pública del sistema. Es un proyecto más junto al AppHost (`Shop.Gateway`), con tu `Program.cs`.

```bash
stratum gateway on              # modo proxy: el frontend manda su propio token
stratum gateway on bff          # modo BFF: el gateway inicia la sesión y guarda los tokens
stratum gateway                 # modo y rutas
stratum gateway off             # lo quita del AppHost (la carpeta se queda)
```

| Ruta del gateway | Llega a |
| --- | --- |
| `/api/v1/customers/...` | El servicio que tiene la entidad `Customer`: una sola API para el frontend. |
| `/services/customers/...` | Cualquier endpoint de ese servicio, sin el prefijo (`/services/customers/scalar`, MCP, health). |
| `/*` | El frontend: la [web pública](#la-web-pública-stratum-web-18), los archivos de `wwwroot` (una SPA: sus rutas cargan `index.html`) o su servidor de desarrollo. |

- Las rutas salen de los `stratum.json`: `GatewayRoutes.g.cs` se regenera con cada `stratum aspire`. Si dos servicios
  tienen la misma ruta, no se adivina: se avisa y solo llega por `/services/<servicio>/...`.
- **Frontend en desarrollo**: `Gateway:Frontend:Url` = su servidor (Vite: `http://localhost:5173`). Abre la dirección
  del gateway: frontend, API y sesión comparten origen (sin CORS, cookies sin problemas, recarga en caliente incluida).
  Desde otro origen: `Gateway:Cors:Origins`.
- **Proxy**: la cabecera `Authorization` que manda el frontend (MSAL, oidc-client...) llega tal cual a los servicios.
- **BFF**: el gateway inicia la sesión con OpenID Connect (código + PKCE), guarda access y refresh token en la sesión,
  en el propio gateway (el navegador nunca los ve: su cookie solo lleva la clave), renueva el access token antes de que
  caduque y se lo manda a los servicios.
  Configura `Gateway:Oidc` (`Authority`, `ClientId`, `ClientSecret`, `Scopes` con el de tu API; en el AppHost:
  `services.Gateway.WithEnvironment("Gateway__Oidc__Authority", ...)`). Sin ella el gateway funciona y `/bff/login`
  responde 503 diciendo qué falta. El frontend:
  - entra con `<a href="/bff/login?returnUrl=/pedidos">`, sale con `/bff/logout` y pregunta quién es con `/bff/user`;
  - manda `X-CSRF: 1` en cada llamada a `/api` (y en los POST/PUT/DELETE de `/services`): otra web no puede añadir esa
    cabecera, así que la cookie sola no basta para llamar a la API.
  - `/bff/user` da también los roles (1.7), para enseñar a cada uno lo suyo. Lo que puede hacer lo comprueban los servicios.
  - Al frontend le llegan sus propias cookies y no las del gateway (1.7): una web hecha en el servidor (Blazor, Razor Pages) necesita la suya para que sus
    formularios funcionen. A los servicios no les llega ninguna.
  - Las sesiones van en memoria (`IDistributedCache`): al reiniciar el gateway hay que volver a entrar. Con varias
    réplicas, un caché compartido (`AddStackExchangeRedisCache`) y las claves de Data Protection compartidas.
  - Las cookies llevan el nombre del sistema (`padel-stratum.session`, `padel-stratum.correlation.…`): en `localhost`
    todos los sitios comparten las cookies sea cual sea el puerto, y así dos sistemas no se pisan. Los inicios de sesión
    a medias (una pestaña cerrada) no dejan cookies acumuladas. Antes de la 0.81.1 los tokens iban en la cookie y, con
    varios sistemas probados en local, el proveedor de identidad respondía **431** (cabeceras demasiado grandes):
    si te pasa con un sistema antiguo, borra las cookies de `localhost` o actualízalo.
- Traza única: frontend → gateway → servicio en el dashboard de Aspire, con el mismo `X-Correlation-ID`.
- En el Studio: **Ejecutar → Gateway (BFF)**. Asistentes de IA: `set_gateway`.

### Backoffice (`stratum backoffice`) (0.68)

Un panel de gestión de todo el sistema, generado de los `stratum.json` de sus servicios y servido por el gateway en
**`/backoffice/`**: React + TypeScript + Vite, en la carpeta `Shop.Backoffice` junto al AppHost.

```bash
stratum backoffice on            # crea Shop.Backoffice, lo añade al AppHost y trae el gateway (BFF con Keycloak)
stratum backoffice               # estado y dirección
stratum backoffice entity Order --display Number --columns "Number, CustomerId, Total" --hide Notes \
  --label "Number=Nº de pedido" --label "Orders=Pedidos" --groups "Datos: Number, CustomerId; Importes: Total, Lines"
stratum backoffice off           # lo quita del AppHost (la carpeta se conserva)
```

| Página | Qué hace |
| --- | --- |
| Inicio | Las entidades de cada servicio, con cuántas filas tienen. |
| Listado | Paginado, columnas ordenables, buscador y filtros por referencia (`?customerId=`), como la API. |
| Detalle | Sus datos (las referencias como enlaces con su nombre, los value objects y las listas de elementos), pestañas con lo que apunta a él (los pedidos de un cliente, con «Nuevo» ya enlazado), editar, borrar y un botón por operación del agregado (con sus parámetros y el 422 de tu regla). |
| Formulario | Alta y edición con las mismas reglas que la API mientras escribes (obligatorio, longitud, formato, patrón, mínimo y máximo); los 400 de la API se marcan en su campo. Enumerados en desplegable, referencias con un buscador, N–M como fichas, value objects y elementos juntos, fechas con calendario. |

- **Sesión**: con el gateway en modo BFF, se inicia sesión con su proveedor (en local, el Keycloak del sistema: `demo` /
  `demo`); el backoffice manda `X-CSRF` y la cookie se queda en el gateway. Sin proveedor de identidad, el gateway va en
  modo proxy y el backoffice no pide sesión.
- **Arrancarlo**: `aspire run`. Aspire instala sus paquetes (`npm install`) y arranca Vite (recarga en caliente); el
  gateway le pasa `/backoffice/`. Hace falta Node.js 22.12 o posterior.
- **Si sus paquetes se quedan a medias** (1.2; una instalación cortada: `Cannot find module …vite.js`): `npm install` puede
  decir que todo está bien con archivos que faltan. El Studio lo comprueba al pulsar **Ejecutar sistema** y ofrece **Reparar y
  ejecutar** o **Ejecutar sin backoffice**; también avisa si falta Node.js o es antiguo. En la terminal, con el sistema parado:
  `stratum backoffice repair` (instala de cero lo que dice `package-lock.json`; tu código no se toca). `stratum check` avisa.
- **Desplegarlo**: `npm run build` en `Shop.Backoffice` comprueba los tipos y lo deja en `Shop.Gateway/wwwroot/backoffice`:
  se despliega con el gateway.
- **Lo generado** (`src/stratum/*.g.*`, se regenera con `stratum aspire`): el modelo del sistema, las páginas y un
  **cliente tipado** de la API de cada servicio (`import { orders } from "./stratum/api/index.g"`), útil también para tus
  frontends.
- **Lo tuyo** (`src/custom/`, Stratum no lo toca): el título, páginas propias en el menú (`routes`), sustituir el listado,
  el detalle o el formulario de una entidad (`pages`), cómo se ve o se edita un campo (`cells`, `fields`) y tus estilos
  (las variables `--bo-*`). `package.json`, `vite.config.ts` y `src/main.tsx` también son tuyos. Si un formulario tuyo
  envía datos, pásalos por `toRequest(entity, values, service)` (de `stratum/core.g`): convierte lo que dan los inputs a
  lo que lee la API en todos los niveles. Antes de la 0.70.5, los números dentro de un value object o de un elemento
  salían como texto y la API respondía 400.
- **Sin código**, en el `stratum.json` de cada servicio (sección `backoffice` de la entidad): el campo que nombra cada fila
  (por defecto, su primer texto: `Name`, `Title`...), las columnas, los campos ocultos (solo opcionales), las etiquetas y
  los grupos del formulario. Asistentes de IA: `set_backoffice` y `set_backoffice_entity`. Si renombras una propiedad,
  sus ajustes la siguen.
- **Su dirección** es la del gateway + `/backoffice/`. Si lo abres por la de Vite (su enlace en el dashboard de Aspire),
  te lleva solo a la del gateway (0.70.1): ahí están la API y la sesión. `/backoffice` sin barra final va a
  `/backoffice/` (antes de la 0.70.2 entraba en un bucle de redirecciones: `ERR_TOO_MANY_REDIRECTS`).
- **En el Studio** (0.69): **Ejecutar → Backoffice** lo activa o lo quita (y trae el gateway si no lo había), con su
  dirección y un enlace cuando el sistema está arrancado; **Entidades → Backoffice → Cómo se ve…** cambia lo de arriba
  para cada entidad (se aplica con el resto de cambios). Al aplicar cambios en un servicio, los archivos generados del
  backoffice se regeneran solos.


### La web pública (`stratum web`) (1.8)

La web que ven tus clientes: páginas con los datos de tus servicios, formularios y lo suyo de cada uno cuando inicia sesión. Se diseña con
[Lienzo](https://github.com/amondejar/lienzo-generator), un editor visual aparte, y es un proyecto Blazor más del sistema: `Shop.Web`.

```bash
dotnet tool update -g Lienzo.Cli    # una vez: el editor
stratum web on                      # crea Shop.Web y, si no lo hay, el gateway
stratum web pages                   # qué páginas tiene, qué le falta a cada una y cuáles propone (1.9)
stratum web pages add --title "Reserva tu pista" --text "Elige hora y juega."    # hace las propuestas
stratum web edit                    # la abre en Lienzo (--page /mis-reservas, en esa página)
stratum web                         # qué puede usar y dónde está
stratum web update                  # vuelve a escribir sus datos y su código
stratum web off                     # la quita del sistema (la carpeta, con tu diseño, se queda)
```

En el Studio: **Web**, con un botón para cada cosa. Asistentes de IA: `set_web` y `web_pages`; para diseñar las páginas, el servidor MCP del propio Lienzo.

**Las páginas, sin empezar de cero (1.9).** Al crear la web, el Studio te propone las que necesita según tus permisos: lo que puede ver cualquiera (*Pistas*) y lo que
cada cliente hace con lo suyo (*Mis reservas*, *Reservar*, *Mis datos*). Lo que solo usa tu personal no se propone: para eso está el backoffice. Marcas las que quieras,
corriges los nombres y **Crear páginas** las hace todas, enlazadas entre ellas y en el menú. Necesita Lienzo 0.3.

- **Los nombres** salen en español si tu modelo está en inglés (`Booking` → *Reserva*, `PricePerHour` → *Precio por hora*): son una propuesta, y lo que no conoce se queda
  como está. Se guardan como etiquetas de la entidad, así que el backoffice también los usa. También se puede nombrar una operación (`--label "Cancel=Anular"`) y, para la web,
  un valor de una enumeración (`--label "Status.Pending=Pendiente"`).
- **La lista de páginas** dice quién ve cada una y qué le falta: un texto de ejemplo, un dato obligatorio que no se pide… **Diseñar** abre Lienzo en esa página, y debajo está
  siempre el siguiente paso. Lo que cambias en Lienzo se ve aquí solo.
- **Más adelante**, *Añadir páginas* ofrece las entidades que aún no las tienen. Lo que ya has diseñado no se toca.
- **Lo que no debería escribir un cliente**, como un precio: si es obligatorio, el formulario tiene que pedirlo, y el asistente te avisa. Si lo calcula tu código, hazlo opcional
  en Entidades y quítalo al crear las páginas.

- **Quién escribe qué.** Stratum, `diseno/datos.json`: tus entidades con sus reglas, estados, operaciones y permisos. Lienzo, el diseño (`diseno/proyecto.json`)
  y su código (`Lienzo/`, `wwwroot/lienzo/`). Lo demás es tuyo: `Program.cs`, el `.csproj` y tus páginas. Todo va a git: para compilar o desplegar no hace falta Lienzo.
- **Sigue a tus servicios.** Al aplicar un cambio en el Studio, o con `stratum aspire`, los datos se ponen al día y Lienzo reescribe el código. Si no lo tienes a mano,
  se avisa; después, `stratum web update`. `stratum verify` comprueba que los datos son los de tus servicios, y `stratum merge` junta dos ramas que los han cambiado.
- **Las etiquetas** son las del backoffice: `stratum backoffice entity Order --label "Order=Pedido"`, o **Entidades → Backoffice**. Vale aunque no tengas backoffice.
- **Quién ve qué**: lo dicen los [permisos](#permisos-quién-puede-hacer-qué-stratum-access-17). Lo que se lee sin iniciar sesión sale para cualquiera; un botón, solo para
  quien puede usarlo; y el servicio lo comprueba siempre. Dale permisos a todo antes de publicarla: sin ellos, quien inicia sesión puede con todo.
- **La sirve el gateway** en `/`, con la sesión del modo BFF: la web no guarda contraseñas ni tokens. No la publiques por su cuenta. Con el gateway en modo proxy y un
  proveedor de identidad no se puede activar: pasa antes a `stratum gateway on bff`.
- **Verla**: arranca con el resto (`aspire run`). Si cambias el diseño con el sistema en marcha, pulsa *Rebuild* en `web`, en el panel de Aspire. Sus trazas salen con las demás.
- **Desplegada con Docker**, las claves de sus formularios van en un volumen (`shop-web-keys`): así un despliegue no estropea el formulario que alguien tenía a medias.
- **De quién es lo que se crea**: si lo dice un texto de la entidad (`CustomerEmail`), el formulario no lo pide. Si lo dice una referencia (`PlayerId.Email`), sale una lista
  con lo que esa persona puede ver, su propia ficha; quien se acaba de registrar tendrá que crearla antes.

#### Registro de clientes (`stratum identity registration`)

```bash
stratum identity registration on [--role cliente]    # cada uno crea su cuenta
stratum identity registration off
```

- En la página de entrar aparece **Registrarse**. Quien lo hace recibe el rol que digas, que tiene que ser de los que solo ven lo suyo. No se abre si queda alguna entidad
  sin permisos: cualquiera podría cambiarla.
- **Hay que confirmar el correo** antes de entrar, porque con él se sabe qué es de cada uno. En local esos correos no salen de tu equipo: el sistema arranca un buzón de
  prueba (Mailpit; su dirección, en **Web** o al abrir el registro).
- **En tu servidor** sigue cerrado hasta que Keycloak pueda enviar correos. En su consola (`https://<tu dirección>/auth/admin`), elige el realm del sistema y
  *Realm settings → Email*: pon los datos de tu proveedor de correo y guarda. Después, vuelve a desplegar. La contraseña del correo se queda en
  Keycloak; Stratum no la ve.
- Al abrirse, Keycloak pide confirmar el correo **también a quien ya tenía cuenta** y no lo tenía verificado. A tu equipo puedes ponérselo tú: *Users → Email verified*.
- Ahí, en un realm que ya existía, el registro pide además un nombre de usuario. Se puede quitar (*Realm settings → Login → Email as username*), pero quien ya tenía cuenta
  puede perder su nombre de usuario y tener que entrar con el correo.
- Asistentes de IA: `set_registration`.

### Monolito modular (`stratum monolith`)

El mismo sistema, desplegado como **un solo proceso**: el gateway ejecuta cada servicio como un módulo suyo.

```bash
stratum monolith on      # el gateway (proxy si no lo había) con todos los servicios dentro
stratum monolith         # estado
stratum monolith off     # vuelta a microservicios: un proceso por servicio
```

- **Los servicios no cambian.** Cada módulo ejecuta su propio `Program` (tu código, su `StratumWiring`, sus
  migraciones) con su propio contenedor de dependencias y su configuración (`modules/<nombre>/appsettings*.json`),
  escuchando solo en `127.0.0.1`. El gateway es la única dirección pública y sus rutas (`/api/v1/...`, `/services/...`)
  llegan a los módulos dentro de la máquina. Puedes volver a microservicios cuando quieras.
- **Eventos dentro del proceso, sin Kafka.** Los servicios eligen el broker con `UseBroker`: como módulos
  (`Messaging:Transport = in-process`) usan el del proceso. El outbox y el inbox de cada módulo siguen en su base de
  datos: el envío espera a que los módulos que escuchan lo procesen, y si el proceso se para antes, el outbox lo vuelve a
  mandar al arrancar (el inbox ignora lo ya procesado). Un módulo que arranca tarde recibe los eventos de los últimos
  minutos.
- **Datos: una sola base de datos, un esquema por módulo.** Cada servicio tiene sus tablas en su propio esquema
  (`orders.*`, `billing.*`; ver abajo), así que los módulos comparten la base de datos del sistema (`shop-db`; con SQL
  Server, `shop-sqlserver-db`) sin mezclarse: cada uno con su `DbContext` y sus migraciones. Como microservicios, cada
  servicio vuelve a su propia base de datos (`orders-db`), con sus tablas en el mismo esquema. Al cambiar de modo, los
  datos se llevan con `--move-data` (abajo). Un servicio anterior a la 0.52 (sin esquema) sigue con su propia base de
  datos también en el monolito, hasta que lo pasas a su esquema.
- **Llevar los datos al cambiar de modo:**

  ```bash
  stratum monolith off --move-data          # enseña qué esquema va de dónde a dónde; no cambia nada
  stratum monolith off --move-data --yes    # con el sistema parado: mueve los datos y vuelve a microservicios
  stratum monolith on --move-data --yes     # y al revés: de la base de cada servicio a la compartida
  ```

  Cada servicio con esquema propio (PostgreSQL) pasa su esquema de una base a otra dentro del contenedor del servidor
  (`pg_dump` → `psql`): tablas, datos, secuencias e índices, y las filas de sus migraciones en `__EFMigrationsHistory`
  (así EF sabe qué tiene aplicado). Lo que el destino tuviera en ese esquema se sustituye, y en el origen se borra solo
  después de copiarlo; si algo falla, el modo no cambia. Con SQL Server, los datos se copian a mano. En el Studio, al
  marcar o desmarcar **Monolito modular** te pregunta si llevar los datos.
- **Sacar un solo módulo a microservicio** (el resto sigue dentro): el camino habitual cuando un módulo necesita escalar
  o desplegarse aparte.

  ```bash
  stratum monolith extract Orders --move-data        # enseña qué esquema se mueve; no cambia nada
  stratum monolith extract Orders --move-data --yes  # con el sistema parado: su esquema a orders-db y Orders fuera
  stratum monolith include Orders --move-data --yes  # de vuelta al monolito, con sus datos
  ```

  Orders pasa a ser un proyecto propio en el AppHost, con su base de datos (`orders-db`); el gateway le sigue enviando
  `/api/v1/orders` y `/services/orders/...`, así que el frontend no cambia. Si algún servicio de fuera usa mensajería,
  los eventos de **todos** los módulos pasan por el broker del sistema (Kafka / Service Bus vuelve al AppHost), para que
  lleguen a los de fuera y desde ellos; si no, siguen dentro del proceso. Las réplicas de un servicio de fuera hacen la
  carga inicial a través del gateway. Queda anotado en el `.csproj` del AppHost (`<StratumExtracted>orders</StratumExtracted>`).
  En el Studio, **Ejecutar → Monolito modular** lista cada servicio con **Sacar a microservicio** / **Volver a meter**.
- **AppHost:** solo el gateway, con la base de datos compartida (y las propias de los servicios sin esquema); ni Kafka
  ni Service Bus. `services.Orders` (en tu
  `AppHost.cs`) es el gateway: lo que le pongas vale para todos los módulos.
- **Ajustes de un módulo:** `Modules:<nombre>:<clave>` en el gateway (`Modules__orders__Auth__Audience`); su puerto,
  `Modules:<nombre>:Port`. Con Keycloak, cada módulo con Autenticación recibe su audiencia así.
- `/health/ready` del gateway espera a todos los módulos; si un módulo se cae, el proceso entero se para (Aspire lo
  muestra parado, no a medias). En el dashboard, cada módulo sale con su nombre en trazas y métricas.
- Generado: `GatewayModules.g.cs` (los módulos y quien los arranca) y `StratumModules.g.targets` (referencias a los
  proyectos de los servicios y sus `appsettings`), importado desde el `.csproj` del gateway.
- En el Studio: **Ejecutar → Monolito modular**. Asistentes de IA: `set_monolith` (con `extract` / `include`).

#### Un esquema por servicio

Desde la 0.52, las tablas de cada servicio nuevo van a un esquema con su nombre (`orders`, `order_lines`), en
`stratum.json` (`persistence.schema`): sus entidades, sus réplicas y su outbox/inbox (lo generado pone el esquema por
defecto del modelo; tu `DbContext` no cambia). El historial de migraciones (`__EFMigrationsHistory`) queda en el esquema
por defecto: en la base compartida lo comparten los módulos, cada uno con sus migraciones. Sin migraciones todavía, el
servicio crea sus tablas al arrancar aunque la base ya tenga las de otros (con `EnsureCreated` no las crearía).

Un servicio anterior a la 0.52 se pasa a su esquema con:

```bash
stratum database schema Orders            # o en el Studio: Datos y migraciones → Usar el esquema orders
```

y una migración (`MoveToSchema`): EF mueve cada tabla al esquema (`RenameTable`), sin perder datos.

### Proveedor de identidad local (`stratum identity keycloak`)

Para probar el login sin montar nada: Keycloak dentro del AppHost, **solo en `aspire run`** (desplegado no se usa: allí
configuras tu proveedor real en `Gateway:Oidc` y `Auth:Authority`).

```bash
stratum identity keycloak       # lo añade
stratum identity                # qué hay y cómo entrar
stratum identity none           # lo quita (el realm se queda)
```

- Arranca en `http://localhost:8180` con el realm del sistema (`Shop.AppHost/Realms/shop.json`):
  - `shop-gateway`: el cliente del gateway BFF, ya configurado (el AppHost le pasa `Gateway:Oidc`). Abre el gateway →
    *Sign in* → `demo` / `demo`.
  - `shop-spa`: un cliente público, para un frontend que inicie sesión por su cuenta (modo proxy).
  - `shop-service-<servicio>` (1.6): un cliente por cada servicio que lee de otros por su cuenta (la carga inicial de sus copias), con su secreto y con acceso
    solo a esos. El AppHost le pasa `ServiceIdentity`. Para tus propias llamadas entre servicios (no en nombre de un usuario):
    `builder.Services.AddHttpClient("players").AddServiceIdentity();`.
  - Una audiencia por servicio en los tokens: los servicios con **Autenticación** los aceptan (el AppHost les pasa
    `Auth:Authority`, `Auth:Audience` y `Auth:RequireHttpsMetadata=false`, porque Keycloak va por http en local).
- El realm es tuyo: añade usuarios, roles o clientes. Stratum solo mantiene los mappers `audience-*` al día con los
  servicios, y a cada usuario sin `realmRoles` le pone `offline_access` (0.70.3): Keycloak no da los roles por defecto
  a los usuarios importados, y sin ese rol el gateway no puede iniciar sesión (pide un refresh token) y falla con
  «Offline tokens not allowed for the user or client». Si escribes los `realmRoles` de un usuario, incluye
  `offline_access`. Se importa en cada arranque: lo que cambies en la consola de Keycloak no se guarda, pon en el archivo lo
  que quieras conservar.
- En el Studio: **Ejecutar → Gateway (BFF) → Proveedor de identidad local**, y el realm en **Código del sistema**.
  Asistentes de IA: `set_identity`.

### Permisos: quién puede hacer qué (`stratum access`) (1.7)

Sin permisos, quien inicia sesión puede hacerlo todo: vale para un backoffice de tu equipo, no para una web en la que entran clientes. Con ellos dices, por
entidad y por acción, qué roles pueden con todo, cuáles solo con lo suyo y qué se ve sin iniciar sesión:

```bash
stratum access owner Booking PlayerId.Email                                  # de quién es cada reserva: de quien tenga el correo de su jugador
stratum access set Booking all --roles empleado
stratum access set Booking read,create,Cancel --roles empleado --own cliente
stratum access set Court read --public                                       # las pistas, sin iniciar sesión
stratum access backoffice empleado                                           # en la carpeta del sistema: quién entra en /backoffice/
stratum access                                                               # cómo queda todo
```

En el Studio: **Permisos**, con una fila por rol y una columna por acción. Asistentes: `list_access`, `set_access` y `set_backoffice_roles`.

- **Acciones**: `read`, `create`, `update`, `delete` y cada operación (`Cancel`); `all`, todas. `signed-in` en lugar de un rol: cualquiera con sesión.
  La primera vez, lo que no digas sigue abierto a cualquiera con sesión (y se avisa). Una operación nueva sin permiso propio es de quien puede modificar.
- **Lo comprueba el servicio** antes de su código, llame quien llame (la web, el backoffice, `/services/...`): 401 sin sesión y 403 sin permiso. Para quien solo
  ve lo suyo, lo de otro no existe: 404, y no sale en las listas ni en sus totales.
- **De quién es cada uno**: un texto de la entidad (`CustomerEmail`), un identificador (`UserId`) o un dato de lo que referencia (`PlayerId.Email`). Se compara con el
  token: el correo (`email`), el identificador (`sub`) o el usuario (`preferred_username`); otro, con `--claim`. Si el correo está en otro servicio y su copia no lo
  trae, Stratum lo añade a la copia: hará falta su migración, y lo que ya había se rellena al arrancar.
- **El correo cuenta solo si está verificado** (`email_verified`): si no, cualquiera podría registrarse con el de otro. Con un proveedor que no lo dice y en el que nadie
  puede registrarse solo, `Auth__TrustEmail=true`.
- **Al crear**, quien solo ve lo suyo puede dejar vacío de quién es (es suyo) y no puede ponerlo a nombre de otro (403). Lo demás lo manda él: **un precio o un estado que
  no deba elegir, compruébalo o calcúlalo en tu código** (Stratum lo avisa al dar el permiso).
- **Tus endpoints** (`<Entidad>Endpoints.cs`) quedan para quien puede modificarlos todos. Para otros: `group.MapGet("/hoy", Hoy).Allow(BookingAccess.Read)`.
  El historial de cambios y el MCP del servicio, igual: solo para quien puede con todo.
- **Las reglas de tu código ven todos los datos**: «no hay otra reserva a esa hora» sigue mirando las de los demás. El permiso limita lo que se pide desde fuera, no lo que
  consulta el servicio.
- **Los servicios del sistema** (sus clientes `<sistema>-service-…` de Keycloak) pueden con todo: leen de los demás para sus copias.
- **Roles**: los da tu proveedor (`realm_access.roles` en Keycloak, `roles` en Entra ID y otros). En el Keycloak local los crea `stratum aspire`: `demo` recibe los que trabajan con
  todo, y cada rol que solo ve lo suyo tiene un usuario para probarlo (`cliente` / `cliente`). En el servidor los crea el despliegue desde GitHub en el Keycloak que ya
  está en marcha, con los usuarios que los tengan en tu realm; a los demás se los das tú en `/auth/admin` → Users → Role mapping.
  **Hazlo antes de contar con ellos: un empleado sin su rol deja de poder entrar.**
- **El backoffice** solo deja entrar a sus roles (necesita el gateway en modo BFF) y no enseña los botones de lo que el usuario no puede hacer.
- **Tests**: cada entidad trae los de sus permisos. `CreateAuthenticatedClient()` puede con todo, como hasta ahora (y cualquier cliente de prueba tuyo que no diga roles); `CreateClientAs("ana@example.test", "cliente")`, solo lo de ese rol.

### Bases de datos del sistema (`stratum database`)

Las bases de datos de los contenedores de Postgres y SQL Server del sistema (Docker o Podman), con su tamaño y el
servicio que usa cada una. Las que no usa ningún servicio (la de un servicio eliminado sin `--drop-database`, una
creada a mano) se pueden borrar; las de los servicios vivos no (se borran al eliminar el servicio).

```bash
stratum database                          # lista, con las que no usa ningún servicio marcadas
stratum database drop old-orders-db --yes # borra una que no usa ningún servicio
```

Se hace con `docker exec` (psql o sqlcmd dentro del contenedor, con su propia contraseña): no hace falta nada
instalado. Un contenedor parado se arranca para la operación y se vuelve a parar. En el Studio: **Sistema → Bases de
datos** (borrar pide escribir el nombre). Asistentes de IA: `databases`.

**Qué contenedor es el del sistema.** El AppHost arranca sus servidores con la etiqueta
`stratum.apphost=<Sistema>.AppHost` (`.WithContainerRuntimeArgs("--label", …)`), y Stratum busca por ella: los
contenedores que quedan parados al reiniciar Docker o la máquina, o los de otros sistemas, no le confunden. Entre
varios del mismo sistema elige el arrancado y, si no, el más reciente. Los contenedores de antes de la etiqueta se
reconocen por el nombre del volumen; si aun así hay dudas, ejecuta el sistema una vez (Aspire recrea el contenedor con
la etiqueta y conserva el volumen con los datos).

**Ver los datos** (Studio, **Sistema → Bases de datos → Ver datos**): las tablas de la base de datos, con cuántas filas
tienen aproximadamente (primero las del servicio, al final las de control: `__EFMigrationsHistory`,
`__StratumReplicas`), y al elegir una, sus columnas con su tipo y sus primeras 100 filas (`NULL` se distingue del
texto vacío). Solo lectura, también con `docker exec`. Útil para comprobar una réplica (`replica_products`) o lo que ha
hecho una migración.

## `stratum add entity`

Por cada entidad genera la entidad (Id UUID v7, `CreatedAt`, `UpdatedAt`), su `IEntityTypeConfiguration`, los DTOs con validación
(400 ProblemDetails gracias a la validación integrada de .NET 10), los endpoints CRUD paginados y sus tests. La primera entidad añade
además el `DbContext`, el health check de base de datos (readiness), `compose.yaml` y una base SQLite en memoria para los tests.

Tipos de `--props`: `string`, `int`, `long`, `decimal`, `bool`, `guid`, `date`, `datetime`. Con `?` la propiedad es opcional.

Reglas para no pisar tu código:

| Archivos | Qué hace Stratum |
| --- | --- |
| `*.g.cs`: propiedades, configuración EF, contratos, CRUD, comandos/queries, tests CRUD, registros, `DbSet`s | Los regenera siempre a partir de `stratum.json`. |
| Clases `partial` sin `.g` (`Product.cs`, `ProductEndpoints.cs`), handlers de eventos, repositorio, `DbContext`, `compose.yaml` | Los crea una vez. A partir de ahí son tuyos. |
| `.csproj`, `Directory.Packages.props`, `appsettings.Development.json` | Solo añade lo que falta. |
| Todo lo demás | No lo toca. |

Tu código va en las clases `partial`: métodos y propiedades calculadas en la entidad, reglas en `EnsureInvariants()` (clean-ddd),
mapeo EF extra en `Customize(builder)` y endpoints propios en `MapCustomEndpoints(group)`.

La entidad queda en `stratum.json`, así que `stratum new --from stratum.json` reconstruye el servicio con todas sus entidades.

**Nombres que el compilador confundiría.** Stratum no deja crear un servicio, entidad, enumerado o tipo con un nombre que
choque con un espacio de nombres o con un tipo de .NET:

- Una entidad (o enumerado, o tipo) que se llame **igual que el servicio**, como la entidad `Product` en el servicio
  `Product`. `Product` ya es el espacio de nombres de todo el servicio (`Product.Api`, `Product.Domain`…), y fuera de su
  carpeta el compilador lo toma por él (`'Product' is a namespace but is used like a type`). Nombra el servicio por su
  dominio o en plural: el servicio `Catalog` o `Products`, con la entidad `Product`.
- Un tipo de .NET que el código usa por su nombre corto: `Task`, `Guid`, `Type`, `File`, `Index`, `Route`, `Version`,
  `CancellationToken`, `Results`… La clase lo taparía en su carpeta y lo haría ambiguo en cada archivo que la importe.
  El mensaje propone un nombre más concreto (`WorkItem`, `Category`, `Document`…).

El código generado usa además el nombre completo de la entidad donde la usa fuera de su carpeta (`DbSet<global::…>` y, en
clean-ddd, `using Product = global::Catalog.Domain.Products.Product;` en Application, Infrastructure y la API). Para un
servicio de antes de la 0.54.1 que ya tenga uno de estos nombres, `stratum upgrade` regenera los `.g.cs` y te avisa de qué
nombres son y qué línea añadir en tus archivos (como `ProductRepository.cs`).

### Listados: paginar, ordenar y buscar

El listado de cada entidad (`GET /api/v1/customers`) admite, además de `page` y `pageSize` (20 por defecto, 100 como
máximo) y los filtros de sus referencias (`?customerId=`):

| Parámetro | Ejemplo | Qué hace |
| --- | --- | --- |
| `sort` | `?sort=name`, `?sort=-createdAt` | Ordena por un dato simple de la entidad, `createdAt` o `updatedAt`; con `-` delante, descendente. Los empates (y sin `sort`) van por orden de creación, así que las páginas son estables. Un campo que no existe da 400 con la lista de los válidos. |
| `search` | `?search=ana` | Los que contienen el texto en alguno de sus textos (sin distinguir mayúsculas). Una entidad sin textos da 400. |

Se combinan: `GET /api/v1/customers?search=ana&sort=-createdAt&page=2`. Funciona igual en las herramientas MCP del
servicio (`list_customers` con `sort` y `search`), la especificación y el `.http` lo documentan, y los tests generados
lo comprueban. En vertical slice está en `CustomerListOptions.g.cs`; en clean-ddd, la query `ListCustomers` lleva `Sort` y
`Search` y la resuelve `CustomerLister.g.cs` (Infrastructure). No se crean índices: si un listado grande se ordena o se
busca mucho por un campo, añade el índice en `Customize(builder)` (`builder.HasIndex(e => e.Name)`).

## Cambiar entidades (`stratum entity`)

```bash
stratum entity list
stratum entity update Product --props "Title:string, Price:decimal, Stock:int" --rename Name=Title --dry-run
stratum entity remove Tag                      # tus archivos de Tag se quedan (y te los lista)
stratum entity remove Tag --delete-own-files   # también los borra
stratum entity convert Product                 # entidades creadas antes de Stratum 0.10
```

- `--props` es la lista completa: lo que no esté se elimina. `--rename Viejo=Nuevo` marca un renombrado; queda en `pendingRenames`
  de `stratum.json` para que la migración conserve los datos (`RenameColumn` en lugar de borrar y crear).
- Si tu código usa una propiedad eliminada o renombrada, Stratum te dice en qué archivos.
- En el Studio es lo mismo: cambia el nombre en la fila para renombrar, borra filas, añade otras o elimina la entidad; la pantalla
  de revisión enseña el diff y cuántos archivos tuyos se tocan (solo al convertir o con "borrar también mis archivos").
- Las entidades creadas antes de la 0.10 tenían todo en archivos tuyos: Stratum no las edita hasta que las conviertes. La conversión
  reemplaza la entidad y los endpoints por clases `partial` vacías y borra contratos, configuración, comandos, queries y tests
  (pasan a `.g.cs`); eventos, handlers y repositorio se quedan como están. Revisa el `--dry-run` y pasa tus cambios a las partial.

### Referencias entre entidades

```bash
stratum add entity Order --props "Number:string, CustomerId:Customer, ParentId:Order?"
```

El tipo de una propiedad puede ser otra entidad del servicio (`Customer:Customer` se convierte en `CustomerId`). Stratum genera:

- La clave ajena (`HasOne<Customer>().WithMany().HasForeignKey(...)`, sin borrado en cascada).
- Al crear o actualizar, comprueba que el `Customer` existe: 400 con el campo en vertical slice, 422 en clean-ddd.
- Al borrar un `Customer` que aún usan pedidos: 409 en vertical slice, 422 en clean-ddd (en lugar de un error de la base de datos).
- Tests que crean antes por la API lo que hace falta (el `Customer` de un `Order`) y uno que comprueba el rechazo de un Id que no existe.
- No se puede eliminar una entidad mientras otra apunte a ella, ni crear referencias obligatorias en círculo (haz una opcional).
- En el Studio, el tipo de la propiedad ofrece `→ Customer`.
- Entre servicios no hay claves ajenas: guarda el Id como `guid` y mantén los datos con [eventos](#escuchar-eventos-de-otro-servicio).

### Relaciones: 1–N, 1–1, N–M y composición (`stratum relation`)

Una referencia es por defecto **1–N** (muchos `Order` para un `Customer`). Además se puede elegir:

| Opción | Qué genera |
| --- | --- |
| `--one-to-one` (1–1) | `WithOne().HasForeignKey<T>()` con índice único; un segundo `Profile` para el mismo `Customer` se rechaza (400 en vertical slice, 422 en clean-ddd). |
| `--on-delete restrict` (por defecto) | No se puede borrar el `Customer` mientras tenga dependientes (409 / 422). |
| `--on-delete cascade` | Borrar el `Customer` borra sus `Profile`. |
| `--on-delete set-null` | Borrar el `Customer` deja la referencia a `null` (solo en referencias opcionales). |
| `--optional` | La clave ajena admite `null`. |

Cada referencia añade un filtro al listado: `GET /api/v1/orders?customerId={id}` (también en las herramientas MCP).

Una relación **N–M** es una lista de ids de otra entidad: un `Customer` tiene varias `Tag` y una `Tag` está en varios
`Customer`.

```bash
stratum add entity Customer --props "Name:string, Tags:Tag[]"        # Tags:Tag[] → la propiedad TagIds
stratum relation add Customer Tag --many                              # lo mismo sobre una entidad existente
stratum relation add Customer.Favorites Customer --many --on-delete cascade
```

| Qué | Cómo |
| --- | --- |
| API | `"tagIds": ["…", "…"]` en la petición y la respuesta (sin elementos, lista vacía). El `PUT` la reemplaza entera. |
| Comprobación | Todos los ids tienen que existir: 400 en vertical slice, 422 en clean-ddd. |
| Filtro | `GET /api/v1/customers?tagId={id}`: los clientes que tienen esa etiqueta (también en MCP). |
| Al borrar una `Tag` | `restrict` (por defecto): 409 mientras algún cliente la tenga. `cascade`: se quita de las listas que la tengan. |
| Base de datos | La lista se guarda en una columna de la entidad (JSON; en PostgreSQL, un array `uuid[]`), como las listas de valores: no hay tabla intermedia ni clave ajena, así que la integridad la comprueba la API. |

Una N–M no es opcional ni 1–1. En el Studio se elige en la relación (**N–M**) o con el valor **Lista (N–M)** de una
propiedad `→ Tag`; en el diseñador de entidades, al arrastrar el ⊕. En MCP, `add_relation` con `many`. Quitar un id de
la lista por un borrado en cascada no publica el evento `CustomerUpdated`.

La **composición** mete un tipo de elemento dentro de la entidad: un solo elemento va en columnas de la misma tabla
(`OwnsOne`, p. ej. `Address_Street`), una lista va en su propia tabla (`OwnsMany`, ver [Listas](#listas)).

```bash
stratum type add PostalAddress --props "Street:string, City:string, Zip:string?"
stratum relation add Profile Customer --one-to-one --on-delete cascade      # Profile.CustomerId, 1–1
stratum relation add Order.ReviewerId Customer --optional --on-delete set-null
stratum relation update Order.CustomerId --on-delete cascade
stratum relation compose Customer.Address PostalAddress                      # un elemento, obligatorio
stratum relation compose Customer.Billing PostalAddress --optional
stratum relation compose Customer.Others PostalAddress --list               # tabla propia
stratum relation list
stratum relation remove Order.ReviewerId
```

Todo pasa por el mismo plan que `stratum entity`: `--dry-run` enseña los ficheros, y los avisos advierten de lo que la
base de datos puede rechazar (una clave obligatoria nueva en una tabla con filas, un índice único con datos repetidos,
varios caminos de borrado en cascada en SQL Server…). Los cambios llegan a la base de datos con una migración:
**Datos y migraciones** en el Studio, o `dotnet ef migrations add …` y `stratum migration review`. Los asistentes de IA
tienen lo mismo en `stratum mcp`: `add_relation`, `update_relation`, `add_composition` y `remove_relation`.

**Diseñador de entidades.** En el Studio, *Entidades → Diseñador de entidades* abre una ventana aparte, como el
diseñador de eventos: tarjetas con las entidades y los tipos de elemento, se arrastra desde ⊕ para relacionar (o
componer, si el destino es un tipo), se elige 1–N/1–1, opcional y qué pasa al borrar, y se pueden crear entidades
con su nombre y propiedades básicas (los detalles, en los diálogos de *Entidades*). Nada se escribe hasta
*Guardar y cerrar*, que aplica todo de una vez o nada. Las relaciones N–M llegarán en una segunda fase; mientras tanto,
modélalas con una entidad intermedia (`OrderTag` con `OrderId` y `TagId`).

### Validaciones (`stratum rule`)

Cada propiedad puede llevar reglas: longitud mínima y máxima, formato (email, url, teléfono) o una expresión regular en
los textos, y un rango en los números (`int`, `long`, `decimal`). Stratum las lleva a todas partes:

| Dónde | Qué genera |
| --- | --- |
| API | Atributos en el contrato (`[MinLength]`, `[MaxLength]`, `[EmailAddress]`, `[RegularExpression]`, `[Range]`): un valor que no cumple responde 400 con el error en su campo. |
| Dominio (clean-ddd) | Las mismas comprobaciones en el agregado (`DomainException`), también para los campos de los tipos de elemento. |
| Base de datos | La longitud de la columna (`HasMaxLength`, 200 si no se indica). |
| Tests, `.http` y especificación | Valores de ejemplo que cumplen las reglas, escenarios con valores no válidos (400) y la regla descrita en cada campo. |

```bash
stratum rule set Customer.Name --min-length 2 --max-length 80
stratum rule set Customer.Email --format email
stratum rule set Address.Zip --pattern "^[0-9]{5}$" --example 28001   # el patrón necesita un valor válido de ejemplo
stratum rule set Product.Price --min 0.01 --max 99999.99
stratum rule set Customer.Email --format none                         # quita una regla; el resto se queda
stratum rule clear Customer.Name                                      # quita todas
stratum rule list
```

Las reglas que no encajan se rechazan antes de escribir nada (una longitud en un número, un mínimo mayor que el máximo, una
expresión regular que no compila, un ejemplo que no cumple). En el Studio están en el diálogo de cada propiedad
(*Entidades → propiedad → Validación*), y los asistentes de IA tienen `set_rules`. Si cambia la longitud de una columna,
crea una migración.

### Enumerados

```bash
stratum enum add OrderStatus --values "Draft, Confirmed, Shipped"
stratum entity update Order --props "Number:string, Status:OrderStatus, Previous:OrderStatus?"
stratum enum update OrderStatus --values "Draft, Confirmed, Shipped, Cancelled"
stratum enum list
```

- Stratum genera el `enum` de C# y lo puedes usar como tipo de propiedad o de parámetro de una operación.
- Se guarda como **texto** en la base de datos (`HasConversion<string>()`) y en el JSON de la API, así que añadir o
  reordenar valores no rompe datos. Un valor desconocido en una petición devuelve 400.
- En los eventos de integración viaja como texto: quien escucha no depende del enum del que publica, y un valor nuevo no
  le rompe nada. AsyncAPI documenta los valores posibles.
- Quitar un valor avisa en el plan, porque las filas que ya lo tengan guardado fallarán al leerse. No se puede eliminar
  un enumerado mientras alguna propiedad lo use.
- En el Studio: **Entidades → Enumerados del servicio**, y en el selector de tipo aparecen como `# OrderStatus`.
- `stratum import openapi` convierte los `enum` de texto de la especificación en enumerados, y la herramienta MCP
  `set_enum` hace lo mismo desde un asistente.

### Listas

```bash
# Listas de valores: tipo básico o enumerado con []
stratum entity update Product --props "Name:string, Tags:string[], Sizes:Size[]"

# Listas de objetos: primero el tipo de elemento, luego la lista
stratum type add OrderItem --props "ProductId:guid, Quantity:int, UnitPrice:decimal, Status:LineStatus"
stratum entity update Order --props "Number:string, Items:OrderItem[]"
stratum type update OrderItem --props "ProductId:guid, Quantity:int, UnitPrice:decimal, Status:LineStatus, Notes:string?"
stratum type list
```

- **Listas de valores** (`string[]`, `int[]`, `OrderStatus[]`…): una columna JSON en la tabla de la entidad (en
  PostgreSQL, un array nativo). Los enumerados se guardan como texto.
- **Listas de objetos** (`OrderItem[]`): cada elemento es una fila de una tabla propia (`order_items`, enlazada con
  `OrderId`) y forma parte de la entidad: no tiene endpoints propios, se lee con ella y se borra con ella. El tipo de
  elemento admite tipos básicos y enumerados (sin referencias ni listas dentro).
- En la API la lista va dentro de la entidad: `"items": [{ "productId": "…", "quantity": 2, "unitPrice": 9.95 }]`. El
  `PUT` **reemplaza la lista entera**; si el JSON no trae la lista, queda vacía. Los campos de texto de cada elemento se
  validan como los de la entidad (400), y en clean-ddd además en el dominio (422).
- Una lista nunca es opcional (`Tags:string[]?` no vale): sin elementos es una lista vacía.
- En los eventos de integración la lista viaja con sus datos; los elementos de una lista de objetos van como un record
  dentro del evento (`OrderCreated.OrderItem`), así que quien escucha no necesita el tipo del que publica.
- Cambiar un tipo de elemento cambia la tabla de las listas que lo usan: crea una migración nueva. No se puede eliminar
  un tipo mientras alguna lista lo use.
- En el Studio: **Entidades → Tipos de elemento**, y en cada propiedad la columna **Valor** (Obligatorio, Opcional o
  Lista); los tipos de elemento aparecen en el selector como `▤ OrderItem[]`. En MCP: `set_type` y `remove_type`.
- `stratum import openapi` convierte los arrays: de valores, a listas; de objetos, a tipos de elemento.
- En clean-ddd, las operaciones del agregado admiten un elemento o una lista como parámetro, para cambiar la lista con su
  propia regla:

  ```bash
  stratum entity operation add Order AddItem --params "Item:OrderItem"          # evento OrderItemAdded
  stratum entity operation add Order RemoveItem --params "ProductId:guid"         # evento OrderItemRemoved
  stratum entity operation add Order ReplaceItems --params "Items:OrderItem[]"
  ```

  `Order.AddItem.cs` nace ya con `Items.Add(item);` (y `ReplaceItems` con `Items = [.. items];`); `RemoveItem` trae la
  línea de ejemplo comentada. La regla («no se tocan las líneas de un pedido enviado») la añades tú.

### Value objects (0.67)

Un **value object** es un valor sin identidad: un importe con su moneda, una dirección, un email. Dos son iguales si lo
son sus campos, es válido desde que se crea y no cambia (se reemplaza por otro).

```bash
stratum valueobject add Money --props "Currency:string, Value:decimal"
stratum rule set Money.Currency --pattern "^[A-Z]{3}$" --example EUR
stratum rule set Money.Value --min 0
stratum valueobject add Email --props "Value:string"          # de un solo campo: es ese valor
stratum rule set Email.Value --format email
stratum entity update Product --props "Name:string, Price:Money, Discount:Money?, Prices:Money[], Contact:Email"
stratum relation compose Order.Total Money                    # o así, en una entidad que ya existe
stratum valueobject list
```

En el Studio (1.2), las reglas de cada campo están en el diálogo del value object, botón **Reglas**. Si además compruebas la
moneda en `Check()`, pon aquí su patrón y un ejemplo: los tests generados usan ese ejemplo, y no un texto cualquiera que tu regla rechaza.

| Dónde | Qué genera |
| --- | --- |
| Dominio | `public sealed partial record Money` con constructor `Money(string currency, decimal value)` que comprueba las reglas de sus campos (si no, `DomainException`: 422 en la API). Igualdad por valor (`new Money("EUR", 10) == new Money("EUR", 10)`); sus campos no se pueden cambiar (ni con `with` desde fuera). |
| Tu archivo | `ValueObjects/Money.cs` (se crea una vez y es tuyo): su comportamiento, con métodos que devuelven otro valor (`Money Add(Money other)`), y sus reglas propias en `partial void Check()`. |
| Base de datos | *Complex types* de EF Core 10: `Price:Money` en columnas de la tabla de la entidad (`Price_Currency`, `Price_Value`), `Money?` opcional, `Money[]` en una columna JSON. Uno de un solo campo es una columna normal con una conversión (`Contact`); su lista, JSON. |
| API | Uno de varios campos viaja como objeto (`"price": { "currency": "EUR", "value": 19.95 }`, con su contrato `MoneyContract` y sus reglas: 400); uno de un solo campo, como su valor (`"contact": "ana@example.com"`). |
| Eventos y documentación | En los eventos de integración, un record anidado (`ProductCreated.Money`) o el valor; en la especificación, su propio apartado. |

**Dentro de los elementos de una lista** (0.70): un tipo de elemento puede llevar value objects, como el precio de cada
línea de un pedido.

```bash
stratum type add OrderLine --props "Sku:string, Quantity:int, UnitPrice:Money, Discount:Money?, Contact:Email"
stratum entity update Order --props "Number:string, Lines:OrderLine[], Total:Money"
```

En la base de datos, cada línea sigue en su tabla (`order_lines`) y su `UnitPrice` es una columna con el value object en
JSON (`{"Currency":"EUR","Value":9.95}`; al leerlo, su constructor lo comprueba de nuevo); `Contact`, una columna con su
valor. En la API y en los eventos van igual que en una entidad (`"unitPrice": { ... }` con `MoneyContract`,
`OrderCreated.Money` anidado), y en el backoffice cada línea se edita en su tarjeta. Un value object no puede llevar otro
dentro: sus campos son de tipos básicos y enumerados.

Sus campos son tipos básicos y enumerados (sin referencias ni listas). Uno de un solo campo tiene ese campo obligatorio y
de tipo básico; uno que se usa como opcional (`Money?`) necesita al menos un campo obligatorio (así EF Core distingue
"sin Money" de "un Money vacío"). Si añades uno obligatorio a una entidad con filas, la migración les deja las columnas
vacías: dale un valor válido en la migración, porque al leerlas el constructor las comprueba. En el Studio están en
**Entidades → Value objects** (`◆ Money` en el selector de tipo); en MCP, `set_value_object` y `remove_value_object`.


### Buenas prácticas y agentes de código

Las plantillas siguen las skills oficiales del equipo de .NET ([dotnet/skills](https://github.com/dotnet/skills):
`dotnet-webapi`, `optimizing-ef-core-queries`, `test-anti-patterns`, `msbuild`), con dos excepciones a propósito: en
vertical slice los endpoints usan el `DbContext` sin capa de servicios, y el `PUT` responde 204.

- **OpenAPI**: cada endpoint lleva nombre, resumen, descripción y sus respuestas (400 de validación incluido); los
  comentarios `<summary>` de los contratos pasan al documento (`GenerateDocumentationFile`).
- **JSON estricto** en los servicios nuevos (`Program.cs`): números como números, nombres de propiedad exactos y sin
  propiedades repetidas.
- **Contratos propios para los elementos de las listas** (`OrderItemContract`): la API nunca expone la clase que guarda EF.
- **`<Servicio>.Api.http`** con las peticiones de cada entidad y operación, encadenadas (el pedido usa el cliente creado
  antes). Stratum lo actualiza mientras no lo edites.
- **Tests enfocados**: crear (201 y `Location`), leer lo creado, que el `PUT` reemplace los datos (con valores distintos y
  los opcionales vacíos, comparando campo a campo), listar y borrar, cada uno por separado.
- **`AGENTS.md`** (y `CLAUDE.md`, que lo importa) en cada servicio nuevo: qué archivos son de Stratum y no se editan, dónde
  va tu código, los comandos y las convenciones, y qué skills de Microsoft instalar. Así Copilot o Claude Code escriben tu
  parte siguiendo las mismas reglas.

Los servicios que ya tenías no cambian de comportamiento: el `.http`, el `AGENTS.md` y el JSON estricto (en
`Program.cs`) solo se crean en servicios nuevos; los endpoints y los tests (`.g.cs`) se actualizan en el siguiente cambio.

### Concurrencia optimista: ETag e `If-Match` (0.73)

Si dos personas abren el mismo registro y guardan, la segunda ya no pisa a la primera sin aviso:

- Cada entidad tiene su **versión de fila** (`RowVersion`), que la base de datos cambia en cada guardado. En PostgreSQL es
  la columna de sistema `xmin`: no añade nada a la tabla. En SQL Server es una columna `rowversion`. No hace falta tocar
  el modelo; `RowVersion` queda reservado como nombre de propiedad.
- **GET y POST** devuelven `ETag: "<versión>"`, y la respuesta incluye `rowVersion`, también en los listados.
  **PUT, DELETE y las operaciones del agregado** aceptan `If-Match: "<versión>"`, responden con el `ETag` nuevo y solo
  guardan si nadie lo cambió entretanto. Si alguien lo cambió, responden **412 Precondition Failed** y no se pisa nada.
- **Sin `If-Match`** funciona como siempre (los clientes que ya tienes no cambian). Si dos guardados chocan justo a la
  vez, el segundo recibe **409**.
- Funciona igual en las dos arquitecturas, también en tus propios endpoints del grupo de la entidad. El filtro está en
  `Features/Concurrency.g.cs`, y el control al guardar en `RowVersions.g.cs`, junto al DbContext.
- El **backoffice** envía la versión al guardar, borrar o lanzar una operación. Si recibe un 412 lo explica («Otro usuario
  lo ha cambiado mientras lo tenías abierto») y ofrece **Recargar**.
- Los tests generados usan SQLite, que no tiene versión de fila: allí `RowVersion` es una columna normal. La prueba de
  punta a punta (`scripts/e2e-test.*`, con PostgreSQL) comprueba el 412.
- **Servicios que ya tienes**: al regenerarlos (`stratum upgrade` o el próximo cambio) reciben la versión de fila. Si ya
  tienen migraciones, crea una. En PostgreSQL no cambia la base de datos, pero EF la necesita para arrancar; en SQL
  Server añade la columna. Si tu DbContext tiene su propio `OnConfiguring`, muévelo a otro nombre: el generado añade el
  interceptor de versiones.

### Historial de cambios (`stratum entity audit`) (0.76)

```bash
stratum entity audit Order          # --off lo desactiva (lo guardado se queda)
```

Cada alta, cambio y baja de la entidad deja una línea en la tabla `audit_entries` del servicio, en la misma transacción
que el cambio:
- **quién**: el usuario autenticado (`preferred_username`, el nombre o `sub`); vacío en un job o un manejador de eventos;
- **cuándo** y la **traza** de la petición (para encontrarla en las trazas);
- **qué**: `Created` con sus campos, `Updated` con cada campo que cambia antes y después (también los de sus value
  objects), y `Deleted`.

`GET /api/v1/orders/{id}/history` lo devuelve, lo más reciente primero (hasta 200), y el backoffice lo muestra en la
pestaña **Historial** del detalle. Las fechas y la versión de fila no cuentan como cambio. Las listas de elementos se
guardan como campos del agregado cuando son columnas (JSON); los elementos que van en su propia tabla no se auditan.
La primera entidad auditada añade la tabla: crea una migración. En el Studio: **Entidades → Historial de cambios**; en
MCP: `set_audit`.

### Los tests generados y tus reglas (0.81)

Los tests de cada entidad (`<Entidad>EndpointsTests.g.cs`) crean, leen, cambian, listan y borran con datos de ejemplo
que cumplen las validaciones de `stratum rule`. Tus reglas de negocio no las conocen: si una reserva no puede solaparse
con otra o el precio sale de la pista, el mismo ejemplo repetido falla. No edites el `.g.cs` (se regenera); ajusta el
ejemplo en un archivo tuyo:

```csharp
// tests/Bookings.Api.Tests/Features/BookingEndpointsTests.Rules.cs
using Bookings.Api.Features.Bookings;

namespace Bookings.Api.Tests.Features;

public sealed partial class BookingEndpointsTests
{
    // Cada petición de los tests pasa por aquí: sequence es distinto en cada llamada (1, 2, 3...) y changed es true
    // en el PUT que cambia los datos. Los tests comprueban después que la API devuelve lo que se envió.
    static partial void AdjustSample(ref BookingRequest request, int sequence, bool changed) =>
        request = request with { StartAt = request.StartAt.AddDays(sequence), Price = 30m };
}
```

Y los datos que tus reglas necesitan antes de empezar, en un archivo tuyo al lado de `ApiFactory.cs`:

```csharp
// tests/Bookings.Api.Tests/ApiFactory.Seed.cs
using Bookings.Infrastructure.Persistence;   // el de tu DbContext: <Servicio>.Api.Data en vertical slice

namespace Bookings.Api.Tests;

public sealed partial class ApiFactory
{
    partial void SeedTestData(BookingsDbContext db) => db.CourtReplicas.Find(TestReplicas.Court)!.PricePerHour = 20m;
}
```

- Los dos son opcionales: sin ellos, los tests son los de siempre.
- `SeedTestData` se llama con la base de datos creada y las filas de `TestReplicas` puestas; se guarda justo después.
- Para los números, mejor una regla (`stratum rule set Booking.DurationMinutes --min 60 --max 120`): el ejemplo la
  cumple solo, también en los tests de dominio.
- Tus tests de cada regla van en tu archivo, con `factory.CreateClient()` (`factory.CreateAuthenticatedClient()` si el
  servicio tiene `auth`: si no, reciben un 401) y las peticiones que quieras.

### Operaciones del agregado (clean-ddd)

```bash
stratum entity operation add Order Confirm
stratum entity operation add Order Cancel --params "Reason:string"          # evento OrderCancelled
stratum entity operation remove Order Confirm
```

Cada operación genera el evento de dominio (`OrderCancelled(OrderId, Reason)`), el comando `CancelOrder` con su handler y
`POST /api/v1/orders/{id}/cancel`. La regla es tuya: Stratum crea una vez `Order.Cancel.cs` con el método vacío (lanza
`DomainException` para responder 422) y no lo vuelve a tocar. Si la entidad publica eventos, la operación publica
`OrderUpdated` con el estado nuevo. En el Studio: **Entidades → Operaciones del agregado**.

- **El nombre, en presente** (`Expire`, `Complete`): es lo que se pide hacer. El evento va en pasado y sale solo
  (`OrderExpired`). Si la operación ya se llama en pasado (`Expired`), el evento la toma tal cual (0.81; antes salía
  `OrderExpireded`) y el Studio avisa.
- **El evento solo se escribe si quieres otro nombre.** Vacío, es el de por defecto y sigue a la operación si la
  renombras (0.81: antes, al abrir y renombrar en el Studio, se quedaba el nombre viejo). Si escribes uno distinto, el
  Studio te recuerda cuál sería el normal.

#### Publicar una operación para otros servicios

```bash
stratum entity operation add Order Ship --params "Carrier:string" --publish   # o: stratum entity operation publish Order Ship
stratum subscribe ../orders Order.Shipped --path ../notifications            # en el servicio que lo escucha
```

Con `--publish`, el evento de la operación es también un **evento de integración propio**: `OrderShipped` en el topic
`orders.order-shipped`, con el id, los datos del pedido después de la operación y los parámetros (`Carrier`). Se publica
por el outbox junto con `OrderUpdated` (si la entidad publica sus cambios), así que quien guarda una copia del pedido
sigue al día y quien tiene que *reaccionar al envío* escucha solo `OrderShipped`, una vez por envío. Aparece en el mapa
de eventos, en AsyncAPI y en los topics del AppHost (Service Bus incluido). Para publicarse, el evento tiene que empezar
por el nombre de la entidad. En el Studio: columna **Publica** de las operaciones; en MCP: `add_operation` con
`publish` o `publish_operation`.

#### Ciclo de vida: estados y transiciones (0.74)

```bash
stratum enum add OrderStatus --values "Draft, Confirmed, Shipped, Cancelled"
stratum entity update Order --props "Number:string, Status:OrderStatus"
stratum entity lifecycle Order --state Status \
  --transition "Confirm: Draft -> Confirmed" \
  --transition "Ship: Confirmed -> Shipped" \
  --transition "Cancel: Draft, Confirmed -> Cancelled"
stratum entity lifecycle Order          # muestra el diagrama;  --off lo quita
```

Una máquina de estados del agregado: qué operación lo lleva de qué estados a cuál. El estado es una propiedad de tipo
enumerado (no opcional) y un pedido nuevo empieza en su **primer valor** (`Draft`). Stratum genera:

- en el dominio, `CanConfirm` (¿se puede ahora?) y `PerformConfirm(...)`, que comprueba el estado, llama a tu regla
  (`Order.Confirm.cs`, como siempre) y deja el estado nuevo. Fuera de sus estados lanza `DomainException`
  (*"Cancel needs Status Draft or Confirmed (it is Shipped)."*), es decir, **422**;
- que `Create` solo acepte el estado inicial y que `Update` no pueda cambiarlo (422): solo lo cambian las operaciones;
- el handler de cada comando llama a `Perform…`; una operación sin transición (`Note`) se puede hacer siempre;
- el diagrama en la especificación (`stratum spec`, Mermaid `stateDiagram-v2`) y en el Studio (**Entidades → Ciclo de
  vida**, con un diálogo para marcar desde qué estados y a cuál lleva cada operación); en MCP, `set_lifecycle`;
- en el backoffice, los botones de las operaciones que no se pueden hacer en el estado actual salen desactivados (con
  *"Solo desde Draft o Confirmed"*) y el estado se ve en el formulario pero no se edita.

`stratum verify` comprueba que los estados existen en el enumerado y que cada transición es de una operación del
agregado; si renombras la propiedad o quitas una operación, el ciclo de vida se ajusta solo.

### El servicio como servidor MCP (feature `mcp`)

```bash
stratum feature on mcp            # o: stratum new Orders --mcp
```

El servicio publica `/mcp` (Streamable HTTP, con [ModelContextProtocol.AspNetCore](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore)):
cada entidad tiene `list_orders`, `get_order`, `create_order`, `update_order` y `delete_order`, y cada operación del
agregado la suya (`cancel_order`). Las herramientas llaman a los mismos métodos que los endpoints HTTP, así que tienen la
misma validación, las mismas comprobaciones de referencias, reglas de negocio, eventos y autenticación (con `auth`, el
cliente MCP envía el mismo token). Un test generado (`McpTests.g.cs`) comprueba el handshake y la lista de herramientas.

### Caché de lecturas (`stratum cache`)

```bash
stratum cache on                       # o: stratum new Orders --cache; en el Studio, Servicio → Features → Caché
stratum cache off --entity Payment     # una entidad que debe leerse siempre de la base de datos
stratum cache                          # estado: qué entidades se cachean
stratum cache store valkey --path .    # el servidor del sistema en Aspire: redis (por defecto), valkey o garnet
```

Con la caché, `GET /api/v1/<entidades>/{id}` y los listados (por página, orden, búsqueda y filtros) leen a través de
[HybridCache](https://learn.microsoft.com/aspnet/core/performance/caching/hybrid): la primera vez de la base de datos y
después de la memoria del servicio y, con Aspire, de un **Redis** (o Valkey, o Garnet: el mismo protocolo) que comparten
todas las instancias. **No hay que invalidar a mano**: un interceptor de EF Core ve lo que guarda `SaveChanges` y olvida las
lecturas de esas entidades, también cuando cambia un elemento de una de sus listas o cuando se borra algo a lo que apuntan
(`on delete: cascade` o `set null`); dentro de una transacción tuya, otra vez al confirmarla. El `DELETE` generado
(que usa `ExecuteDelete`) las olvida él mismo. Funciona igual en vertical slice y en clean + DDD, y en el monolito modular.

- **Qué cachear:** todas las entidades del servicio, salvo las que excluyas (`--entity`, o el check **Caché** de la entidad
  en el Studio). Excluye las que cambian a cada momento o deben leerse siempre recién salidas de la base de datos.
- **Configuración** (sección `Caching` de appsettings): `Expiration` (5 min), `LocalExpiration` (30 s: lo que una instancia
  guarda en su propia memoria; el cambio hecho en otra instancia le llega, como mucho, pasado ese tiempo) y `Enabled`
  (`false` lee siempre de la base de datos, útil para descartar la caché al investigar un problema).
- **Tu código:** inyecta `EntityCache` y usa `cache.GetOrCreateAsync<Order, T>("clave", ct => ..., cancellationToken)`:
  se olvida con los cambios de `Order` como lo generado. Tras `ExecuteUpdate`/`ExecuteDelete` o SQL tuyo (no pasan por
  `SaveChanges`), llama a `cache.InvalidateAsync<Order>()`. Para lo que no depende de entidades, `cache.Cache` es el
  `HybridCache`.
- **Aspire:** con algún servicio con caché, el AppHost arranca el servidor de caché (`cache`) y se lo pasa solo a esos
  servicios (`ConnectionStrings:cache`). Si el servidor no está, el servicio sigue funcionando: lee de la base de datos.
  Sin Aspire ni `ConnectionStrings:cache`, cada instancia cachea en su memoria.
- Un test generado por entidad (`CachedReadsFollowTheChanges`) comprueba que tras un `PUT` o un `DELETE` el `GET` y el
  listado ya no devuelven lo cacheado.

## Importar una especificación OpenAPI

```bash
stratum import openapi orders.yaml --dry-run                 # qué saldría, sin escribir nada
stratum import openapi orders.yaml -a clean-ddd -o orders    # servicio nuevo (acepta las opciones de 'stratum new')
stratum import openapi https://…/openapi.json --path billing # entidades nuevas en un servicio existente
```

OpenAPI 3.x o Swagger 2.0, en JSON o YAML:

- Cada recurso CRUD (`/orders` y `/orders/{id}`, con o sin prefijo `/api/v1`) es una entidad, con las propiedades de su
  esquema (`allOf` incluido; `snake_case` pasa a PascalCase; `id`, `createdAt` y `updatedAt` ya los genera Stratum).
- Una propiedad que apunta a otro recurso (`$ref` o `customer_id` con formato uuid) es una referencia.
- `POST /orders/{id}/cancel` es la operación `Cancel` del agregado en clean-ddd (con los datos del cuerpo como parámetros).
- Los arrays pasan a [listas](#listas): de valores, o de objetos con su tipo de elemento.
- Al final, la lista de lo que no se ha podido traducir (objetos anidados fuera de una lista, listas de listas…) y de los endpoints que no son CRUD,
  para que sepas qué escribir a mano.
- En el Studio: **Servicios → Crear un servicio desde OpenAPI** rellena el servicio nuevo para que lo revises antes de aplicar.
- En un asistente de IA: la herramienta `import_openapi` del [servidor MCP](#asistentes-de-ia-stratum-mcp).

## Features en un servicio existente (`stratum feature`)

```bash
stratum feature list
stratum feature off docker openApi --dry-run
stratum feature on auth
stratum feature convert --dry-run     # Program.cs de antes de la 0.12
```

Desde la 0.12, `Program.cs` solo llama a `builder.AddStratumWiring()` y `app.UseStratumWiring()`; lo que activa cada feature
(Stratum.ServiceDefaults.*, OpenAPI + Scalar, auth, validación, entidades) está en `StratumWiring.g.cs`, que Stratum regenera.
Tus servicios y middleware van en `Program.cs`, después de esas llamadas.

Al activar `auth`, el usuario de los tests (`CreateAuthenticatedClient`) va en `ApiFactory.g.cs` (1.2; antes, en `ApiFactory.cs`,
y si lo habías tocado los tests dejaban de compilar), y Stratum te dice qué tests tuyos llaman a la API sin usuario.

Al activar o desactivar una feature, Stratum:

- regenera `StratumWiring.g.cs` y el resto de `.g.cs`;
- añade o quita sus paquetes en `.csproj` y `Directory.Packages.props` (solo los que puso él; los tuyos no los toca);
- crea sus archivos (Dockerfile, workflow de CI, proyecto de tests…) y, al desactivarla, los borra **solo si siguen como él los
  generó**; si los cambiaste, te avisa en lugar de borrarlos o actualizarlos.

En el Studio, los interruptores de Features funcionan también en servicios existentes, con el mismo plan y diff antes de aplicar.

### `.g.cs` editados a mano

Cada `.g.cs` termina con `// stratum-hash: …`. Si lo editas a mano, Stratum lo detecta y te avisa antes de regenerarlo (y marca el
archivo como tuyo en la revisión): pasa ese cambio a la clase `partial` o a las plantillas del equipo.

## Migraciones guiadas

Después de cambiar entidades, la migración de EF Core tiene que reflejarlo sin perder datos:

```bash
dotnet ef migrations add RenameTitle --project src/Shop.Api      # clean-ddd: --project src/X.Infrastructure --startup-project src/X.Api
stratum migration review --dry-run                                   # qué cambiaría y qué borra datos
stratum migration review                                             # corrige la migración y vacía pendingRenames
```

- Los renombrados de `stratum.json` se convierten en `RenameColumn` (EF Core generaría `DropColumn` + `AddColumn` y se perderían
  los datos). Si además cambia el tipo, se añade un `AlterColumn` y se avisa: fallará si la base de datos no puede convertir los valores.
- Avisa de todo lo que borra datos (`DropTable`, `DropColumn`) y de los cambios que pueden fallar con datos existentes
  (cambio de tipo, columna que pasa a obligatoria, longitud máxima menor).
- En el Studio (página del servicio, sección Migraciones) es un solo paso: **Comprobar** dice si las entidades tienen cambios sin
  migración, **Crear y revisar migración** la crea y la corrige, **Ver SQL** enseña el script y **Deshacer esta migración**
  la quita (y devuelve sus renombrados a `stratum.json`).
- **Deshacer** pregunta a la base de datos del sistema, dentro de su contenedor, si la migración está aplicada (`dotnet ef
  migrations remove` lo pregunta con la cadena de `appsettings.Development.json`, `localhost:5432`, que no es la base de datos
  de Aspire: por eso fallaba con «Failed to connect to 127.0.0.1:5432»). Si no lo está, la quita como EF: sus archivos y el
  `ModelSnapshot` vuelve al modelo anterior. Si lo está, avisa y ofrece **Revertir en la base de datos y deshacer**: ejecuta
  allí su SQL de vuelta (`Down`, que borra lo que creó) y después la quita. Desde la terminal:
- Deshacer una migración **no deshace el cambio de las entidades**: el Studio lo avisa (el servicio no arrancará hasta que
  una migración lo recoja) con **Crear la migración otra vez**, o deshaz el cambio en Entidades / Mensajería.
- Al pulsar **Ejecutar**, el Studio comprueba los servicios cuyas entidades han cambiado después de su última migración
  (`dotnet ef migrations has-pending-model-changes`): si alguno tiene cambios sin migración, no arrancaría, así que lo
  avisa antes con **Crear las migraciones y ejecutar** (revisadas: los renombrados no borran datos; si una borra datos,
  se para para que la revises) o **Ejecutar igualmente**.

  ```bash
  stratum migration undo --path orders            # comprueba y la quita; si está aplicada, te lo dice
  stratum migration undo --path orders --revert   # con el sistema parado: la revierte en la base de datos y la quita
  stratum migration undo --path orders --offline  # sin consultar ninguna base de datos (si sabes que no está aplicada)
  ```
- Todo eso compila el servicio. Con el sistema arrancado, en Windows sus archivos están bloqueados: el Studio lo avisa con
  un botón para detenerlo, y si la compilación falla explica por qué (archivos bloqueados o los errores del compilador),
  en lugar del «Build failed» de `dotnet ef`.

## Eliminar un servicio

```bash
stratum service remove orders                 # enseña todo lo que se eliminaría; no toca nada
stratum service remove orders --yes           # lo elimina
stratum service remove orders --drop-database --yes   # y borra también su base de datos
stratum service remove D:/apis/payments --path C:/servicios --keep-files --yes   # solo lo saca del sistema
```

Se elimina el servicio y lo que cuelga de él:

- su carpeta (código, tests, migraciones, `stratum.json`). Con `--keep-files` (solo para servicios de otras carpetas) se conserva;
- las suscripciones de otros servicios a sus eventos: sus contratos y los handlers que no hayas tocado (de los que sí, avisa);
- su entrada en `stratum.workspace.json` y sus referencias en el AppHost y la solución, que se regeneran.

Su base de datos (`orders-db`) se conserva salvo que pidas borrarla con `--drop-database` (en el Studio, la casilla
*Borrar también la base de datos*). Stratum busca el contenedor del servidor que arranca Aspire (`postgres-…` o
`sqlserver-…`, en Docker o Podman; el que lleva la etiqueta `stratum.apphost` de este AppHost) y ejecuta `DROP DATABASE`
con el cliente del propio contenedor (`psql` o `sqlcmd`), así que no necesita contraseñas. Si el contenedor está parado,
lo arranca un momento y lo vuelve a parar. El servidor, su volumen y las bases de datos de los demás servicios se quedan.
Si no encuentra el contenedor (otro servidor, sin Docker), el servicio se elimina igual y te da el SQL para borrarla a
mano. Los topics de Kafka siguen en el broker: Stratum te dice cuáles son para que los borres desde Kafka UI.

En el Studio: **General → Zona peligrosa → Eliminar**, con el mismo resumen y confirmación escribiendo el nombre del
servicio.

Al quitar una entidad o dejar de publicar sus eventos, los servicios que los escuchaban aparecen marcados en el mapa de
eventos; `stratum subscribe --sync --prune` (o *Quitar* en su Mensajería) limpia esas suscripciones.

## Servicios en otras carpetas (`stratum.workspace.json`)

Un sistema es una carpeta con servicios dentro, pero un servicio puede vivir en otra ruta (otro disco, otro repositorio):

```bash
stratum new Payments -o D:/apis/payments
stratum workspace add D:/apis/payments --path C:/servicios   # lo apunta en C:/servicios/stratum.workspace.json
stratum workspace list --path C:/servicios
stratum aspire --path C:/servicios                            # el AppHost lo incluye
```

En el Studio, **Nuevo servicio → Ubicación** (con un explorador de carpetas) y **Añadir un servicio de otra carpeta** hacen lo mismo.

## El sistema en GitHub (`stratum github`)

Trabaja con el repositorio que ya tengas (o crea uno, o usa uno de tu cuenta) y lo mantiene: qué ha cambiado en cada
servicio, su CI y sus pull requests. Usa **git** y
**gh** (la herramienta oficial de GitHub: `winget install GitHub.cli` y después `gh auth login`, una vez); Stratum no guarda
ninguna contraseña ni token. Si no están en el PATH del Studio o del MCP (instalados después de abrirlos, o una carpeta
que no llegó al PATH), Stratum los busca en el PATH actual de Windows y donde los dejan sus instaladores
(`C:\Program Files\Git\cmd` o `\bin`, `C:\Program Files\GitHub CLI`); lo mismo con Docker y Podman.

```bash
stratum github check                                   # git, gh y con qué cuenta de GitHub
stratum github detect                                  # qué tiene ya la carpeta: su repositorio, su remoto, servicios con el suyo
stratum github connect                                 # trabajar con ese repositorio tal como está (no crea ni sube nada)
stratum github repos [--owner acme]                    # los repositorios de tu cuenta (o de una organización)
stratum github link acme/shop                          # usar uno de tu cuenta: si está vacío, el sistema se sube ahí
stratum github publish --path C:/servicios             # enseña qué hará; con --yes crea lo que falte y sube el sistema
stratum github publish --layout service --yes          # un repositorio por microservicio (más el del sistema)
stratum github status                                  # por repositorio y servicio: cambios, commits por subir/bajar, CI y PRs
stratum github save "Renombrar Name a Title"           # rama + commit + push + pull request (enlazados si son varios)
stratum github save "Arreglo" --services orders        # solo los cambios de Orders
stratum github save "Typo" --direct                    # sin pull request: a la rama actual
stratum github update                                  # tras fusionar: vuelve a main, al día, y borra las ramas fusionadas
stratum github clone acme/shop                         # baja el sistema entero (y los repositorios de sus servicios)
```

- **Lo que ya existe se usa, no se crea otra vez.** Si la carpeta ya es un repositorio con su remoto en GitHub,
  `status` lo dice y `connect` lo anota en `stratum.workspace.json`: ni repositorio nuevo, ni commit, ni push, ni
  workflows (`stratum github workflows on` si los quieres). Los servicios que ya son un repositorio propio en GitHub
  siguen siéndolo, también en un repositorio para todo el sistema. `publish` solo crea lo que falta: si ya hay un
  repositorio vacío con ese nombre lo usa, y si tiene contenido no lo pisa (elige otro con `--name`). `link` usa uno
  de tu cuenta: vacío, sube el sistema; con contenido, solo si la carpeta está vacía (lo trae ahí). Para dejar de
  usar GitHub en el sistema sin tocar git ni GitHub: `stratum github disconnect`.
- **Un repositorio para todo el sistema** (por defecto, `--layout system`): un cambio que toca varios servicios es un solo
  pull request, y Aspire, el gateway y el monolito modular funcionan tal cual. GitHub solo lee los workflows de la raíz:
  Stratum escribe uno por servicio (`.github/workflows/orders.yml`, que solo se ejecuta si cambia `orders/`) y otro que
  compila el AppHost (`system.yml`). Los regenera al publicar y al subir cambios; el que quite su primera línea es tuyo.
- **Un repositorio por microservicio** (`--layout service`): cada servicio con el suyo (`acme/shop-orders`, con su
  `ci.yml` de siempre) y el del sistema con el AppHost y el gateway (su `.gitignore` deja fuera las carpetas de los
  servicios). Un cambio que toca varios abre un pull request en cada uno, enlazados entre sí: fusiónalos a la vez.
  Un servicio que vive fuera de la carpeta del sistema tiene siempre su propio repositorio.
- Los repositorios son privados (`--public` para públicos), van en tu cuenta o en `--owner <organización>` y quedan
  apuntados en `stratum.workspace.json` (`"github"`), para que `stratum github clone` lo baje todo.
- En los repositorios que crea, `main` queda protegida (los cambios entran por pull request; tú, como administrador,
  puedes saltártelo). En los planes gratuitos de GitHub no se puede en repositorios privados: Stratum lo dice y sigue.
  Los que ya existían conservan sus reglas.
- En el Studio: **Sistema → GitHub**. Si la carpeta ya está en GitHub, **Trabajar con estos repositorios**; si no,
  **Crear un repositorio nuevo** (dónde: tu cuenta o una organización; nombre; público o privado; con o sin workflows)
  o **Usar uno de tu cuenta** (la lista de tus repositorios, con buscador: usarlo con este sistema o traerlo a otra
  carpeta). Después, el estado con el CI de cada servicio, subir cambios marcando servicios y bajar cambios. Asistentes
  de IA: `github_status`, `github_repos`, `github_connect` y `github_save`.

## Mensajería entre servicios (Kafka o Azure Service Bus)

```bash
stratum messaging on --broker kafka        # o azureServiceBus, o inMemory (solo dentro del proceso)
stratum events on Product                  # publica ProductCreated / ProductUpdated / ProductDeleted
stratum aspire                             # añade Kafka y Kafka UI, o el emulador de Service Bus, al AppHost
```

En el Studio: **Servicio → Mensajería entre servicios** (broker) y **Entidades → Eventos para otros servicios** (qué entidad publica).

**No hace falta activar la mensajería antes.** Publicar eventos (`events on`, `--publish` en una operación, la casilla
**Publica**) o escuchar uno (`subscribe`, **+ Escuchar**, arrastrar en el mapa) la activa si el servicio no la tenía, con
el broker que usa el resto del sistema (Kafka si no hay otro), y lo avisa. `messaging on` sigue sirviendo para elegir
otro broker.

Al crear un servicio en el Studio eliges su **carpeta** dentro del sistema: navegas por las carpetas (las que ya son
servicios aparecen marcadas y no se pueden usar), y con **+ Nueva carpeta** creas las que quieras (`backend`,
`backend/ventas`…). Stratum encuentra los servicios hasta 5 niveles por debajo de la carpeta del sistema, y el AppHost
los incluye a todos. Una carpeta fuera del sistema sigue siendo posible («Usar una carpeta fuera del sistema…»). Por
consola es lo mismo con `-o`: `stratum new Sales -o backend/ventas/sales`.

**Abrir el código y compilar desde el Studio.** Abajo a la izquierda eliges tu editor (Visual Studio, VS Code o Rider, si
están instalados, o la aplicación predeterminada). Con él:

- **Abrir en Visual Studio** (barra superior): la solución del servicio; si hay AppHost, la del sistema, con todos los
  servicios. En **Ejecutar → Código de todo el sistema**, la solución del sistema.
- **Abrir el archivo que toca editar**: la regla de cada operación (`Order.Ship.cs`, en Entidades → Comportamiento), el
  handler de cada evento escuchado (en Mensajería) y cualquier archivo de **Código generado**.
- **Compilar y probar** (menú del servicio): `dotnet build` y `dotnet test` con la salida en directo y un resumen: tests
  que pasan y fallan (con el motivo) y errores de compilación con archivo y línea, que se abren en el editor con un clic.
  En **Ejecutar**, lo mismo para todo el sistema.

El Studio se entera de los cambios hechos fuera (consola, asistente de IA, editor): recarga el servicio abierto, o, si
tienes cambios sin aplicar, te avisa y te deja elegir.

Qué genera:

- `StratumWiring.g.cs`: `AddStratumMessaging("shop").UseKafka(...).UseEntityFramework<ShopDbContext>()`.
- Tablas `msg_outbox` y `msg_inbox` (`MessagingConfiguration.g.cs`): crea la migración después de activar la mensajería.
- `IntegrationEvents/ProductIntegrationEvents.g.cs`: el contrato público, con topic `shop.product-created`, etc.
  - Vertical slice: los endpoints publican con `IEventBus` en la misma transacción que el cambio.
  - Clean + DDD: `ProductIntegrationEventsMapper.g.cs` convierte los eventos de dominio en eventos de integración al guardar.
- Tests: el broker se sustituye por uno en memoria (`ApiFactory.g.cs`), no hace falta Kafka.
- AppHost: `AddKafka("kafka").WithKafkaUI()` y `WithReference(kafka).WaitFor(kafka)` en cada servicio con Kafka.
- AppHost con Azure Service Bus: `AddAzureServiceBus("servicebus").RunAsEmulator()`, un topic por evento publicado y una
  suscripción por servicio que lo escucha (el emulador no crea entidades al vuelo, por eso las declara el AppHost). En Azure
  real usa la misma cadena `ConnectionStrings:servicebus`, o `Messaging:AzureServiceBus:CreateEntities=true` para que el
  servicio cree topics y suscripciones al arrancar.
- Los servicios que se hablan tienen que usar el mismo broker: `stratum events map` avisa si no.

### Escuchar eventos de otro servicio

```bash
stratum subscribe ../orders Order.Created --path billing   # o "Order" para Created, Updated y Deleted
stratum unsubscribe Orders Order.Created --path billing
stratum subscribe --sync --path billing                    # si Orders cambió los datos del evento
stratum events map                                         # quién publica y quién escucha cada evento
```

- Stratum copia el contrato en `IntegrationEvents/Orders/OrderCreated.g.cs` (en `stratum.json` queda una copia de sus datos, así que
  el servicio se genera aunque `orders` esté en otro repositorio) y crea `Events/Orders/OrderCreatedHandler.cs`, que es tuyo.
- El handler se ejecuta una vez por evento (inbox), con reintentos y dead-letter; lo que guardes en él se confirma junto con
  el registro del inbox.
- En el Studio: **Servicio → Eventos que escucha** (elegir de los eventos que publican los demás servicios, actualizar el
  contrato cuando cambia) y **Sistema → Mapa de eventos**.
- El handler de cada servicio va por su cuenta: si uno se rinde (dead-letter), los demás handlers del mismo servicio
  procesan el evento igual, y al reintentarlo solo se ejecuta el que falló.

#### Cambios que rompen contratos

Al cambiar las entidades o los eventos de un servicio, Stratum compara lo que publicará con lo que espera cada servicio
del sistema que lo escucha (su copia del contrato) y lo avisa en el plan, antes de aplicar (CLI, Studio y MCP):

```text
⚠ Cambio que rompe el contrato con Addresses:
  ✕ CustomerCreated.Email cambia de string a int y Addresses lo usa (lo copia su réplica): no podrá leer el evento (irá a dead-letter).
  · CustomerCreated añade Vip: Addresses lo ignora hasta que actualice su copia del contrato.
  Después: stratum subscribe --sync en Addresses (o «Actualizar contrato» en su Mensajería), y revisa sus handlers. ...
```

Rompe el contrato quitar o renombrar un dato que el otro servicio usa, cambiar su tipo, hacerlo opcional cuando el otro lo
espera siempre o dejar de publicar el evento. Añadir datos o hacer obligatorio uno opcional es compatible. Los servicios
del sistema son los de la carpeta que contiene al servicio (como en `stratum aspire`).

Desde la 0.69 el aviso va **primero** y dice **qué archivos tuyos** del otro servicio usan lo que se rompe (los que no
compilarán o recibirán el dato vacío):

```text
✕ ESTE CAMBIO ROMPE EVENTOS QUE ESCUCHAN ORDERS (detalle abajo; comprueba el sistema con: stratum events check)

⚠ Orders escucha estos eventos: se actualiza también al aplicar (lo que copia de ellos).
  ✕ ProductUpdated deja de llevar Price, que Orders usa.
      lo usa: src/Orders.Api/Events/Catalog/ProductUpdatedHandler.cs
```

- **En el Studio**, mientras editas: un aviso rojo en la barra de arriba («✕ Rompe eventos de Orders») y en **Entidades**,
  con cada servicio afectado, cada campo y los archivos que lo usan. **Revisar y aplicar** no deja aplicar un cambio que
  rompe hasta que marcas «Lo sé: aplicar igualmente». El diseñador de entidades lo enseña también antes de guardar.
- **El sistema entero**, en cualquier momento: `stratum events check` compara lo que cada servicio que escucha espera con lo
  que su publicador publica ahora. Encuentra lo que un solo cambio no enseña: un consumidor que se quedó atrás
  (`--no-consumers`, un `stratum.json` editado a mano, otra rama), un evento que ya no se publica. Sale con código 1 si algo
  se rompe, para CI. En el Studio, el mismo resultado arriba del **Mapa de eventos**; para asistentes de IA,
  `check_event_contracts`.

```text
$ stratum events check
✕ Orders: se rompe lo que escucha
  ✕ ProductUpdated ya no lleva Price, que Orders usa: le llega vacío.
      lo usa: src/Orders.Api/Events/Catalog/ProductUpdatedHandler.cs
  · ProductUpdated lleva también Sku: Orders lo ignora hasta que actualice su copia del contrato.
  → stratum subscribe --sync --path orders   (y revisa sus handlers)
```

#### Los servicios que escuchan siguen el cambio

Al aplicar el cambio en el publicador, los servicios que escuchan sus eventos **se actualizan con él** (CLI, Studio y MCP),
y el plan lo enseña antes:

```text
✔ También en Orders (escucha estos eventos):
  · réplica de Product: Name → Title (su migración renombra la columna: los datos se conservan)
  · contrato de ProductCreated copiado de nuevo
  ~ orders/src/Orders.Api/Replicas/Catalog/ProductReplica.g.cs
  ~ orders/stratum.json
  → La tabla de su réplica cambia: crea su migración (...). Al arrancar, la réplica se recarga sola desde el publicador.
```

- Su copia del contrato se copia de nuevo (como `stratum subscribe --sync`).
- Su réplica deja de copiar lo que ya no se publica y toma el tipo nuevo. Un **renombrado** (`--rename Name=Title`) pasa a la
  réplica como renombrado: queda en su `pendingRenames` y su migración hace `RenameColumn` (con `stratum migration review`
  o el Studio), sin borrar la columna. Los campos nuevos no se añaden solos a la réplica: qué copia lo decide ese servicio
  (`stratum replica fields`).
- Tus handlers de esos eventos no se tocan: si usan un campo que cambia, el compilador te lo dirá. Despliega los dos a la vez.
- En el Studio, **Aplicar** lo enseña en «Servicios que escuchan estos eventos», con una casilla para no hacerlo. En la
  CLI, `--no-consumers` lo deja como antes (después, `stratum subscribe --sync` en cada uno).

### Compatibilidad entre versiones (0.82)

`stratum events check` compara el sistema consigo mismo, tal como está ahora. Pero al desplegar conviven dos versiones:
los mensajes que la anterior dejó en el broker (hasta que caducan), sus servicios mientras el despliegue avanza y, si hay
que volver atrás, su código sobre la base de datos ya migrada. `--against` compara con lo desplegado, leído de git
(una rama como `origin/main` o la etiqueta de la versión: `v1.4.0`):

```text
$ stratum events check --against v1.4.0
Frente a lo desplegado (v1.4.0):
  ✕ Los ProductCreated que publicó la versión de v1.4.0 (aún en el broker) no llevan Sku, que Orders espera siempre:
    le llegarán vacíos. Hazlo opcional (string?) o espera a que caduquen en el broker.
  ✕ Orders de la versión de v1.4.0 (mientras se despliega, o si vuelves atrás) espera Price en ProductCreated, que esta
    versión ya no envía: le llegará vacío. Quítalo en dos versiones: primero que Orders deje de usarlo, después el campo.

$ stratum migration check --against v1.4.0
✕ Orders: la versión de v1.4.0 no funcionaría con su base de datos migrada
  RenameNumber
    ✕ renombra orders.Number a Code: la versión anterior la busca con el nombre de antes
  AddNotes: solo añade
```

- **Eventos**: los servicios nuevos leen los mensajes antiguos (un campo que esperan siempre y esos mensajes no llevan,
  o con otro tipo) y los servicios de la versión desplegada leen los nuevos (un campo que esperan y ya no se envía). Un
  campo de más no importa: el consumidor lo ignora.
- **Migraciones**: las que se añaden desde esa versión, y si su código seguiría funcionando con ellas. Rompen la vuelta
  atrás borrar o renombrar tablas y columnas, cambiar un tipo, una columna que pasa a obligatoria o una nueva obligatoria
  sin valor por defecto; avisa de un índice único, una clave ajena o SQL a mano. Añadir (tablas, columnas opcionales o
  con valor por defecto, índices) es seguro.
- **La receta, expandir y contraer**: lo que rompe se hace en dos versiones. Primero se añade (la columna nueva copiando
  los datos, el campo nuevo como opcional) y la versión anterior sigue funcionando; cuando ya no se va a volver a ella,
  la siguiente quita lo viejo. Si hay que volver atrás con una migración que rompe: `stratum migration undo`.
- Las dos salen con código 1 si algo se rompe. En el CI del sistema (`stratum github`), cada pull request las ejecuta
  frente a su rama base en un paso que avisa sin bloquear: a veces romper es la decisión (la segunda versión de un
  expandir y contraer).

### Réplicas de entidades de otros servicios (`stratum replica`)

Una réplica es una copia local de una entidad de otro servicio (solo los datos que elijas), al día con sus eventos
`Created`, `Updated` y `Deleted`. Sirve para comprobar que algo existe o mostrar sus datos sin llamar al otro servicio:
`Addresses` sabe si un cliente existe y cómo se llama aunque `Customers` no esté disponible.

```bash
stratum replica add ../customers Customer --fields "Name, Email" --path addresses   # sin --fields: todos los datos simples
stratum replica fields ../customers Customer --fields "Name" --path addresses        # cambiar lo que se copia
stratum replica list --path addresses
stratum replica remove Customers.Customer --path addresses
```

- Stratum genera la clase `CustomerReplica` (tabla `replica_customers`, con `Id`, los datos elegidos y `LastEventAt`) y un
  handler que inserta, actualiza o borra la fila con cada evento (una vez por evento, inbox). Un evento antiguo que llega
  tarde se ignora. Todo es `.g.cs`: no se edita a mano.
- Vertical slice: se lee con `db.CustomerReplicas`. Clean-ddd: los casos de uso usan `ICustomerReplicas`
  (`FindAsync`, `ExistsAsync`), registrado en Infrastructure.
- El publicador tiene que publicar los tres eventos (`stratum events on Customer`) y el servicio que guarda la copia
  necesita base de datos; la mensajería se activa sola si hace falta. Crea una migración después.
- Las suscripciones que usa la réplica no crean handlers tuyos. Si además quieres reaccionar a uno de esos eventos,
  `stratum subscribe` crea tu handler y los dos se ejecutan; `unsubscribe` quita el tuyo y la réplica sigue al día. El evento de una operación (`Order.Shipped`) la réplica no lo lee: `unsubscribe` lo quita del todo (antes de la 0.81 se quedaba en el `stratum.json`).
- Es consistencia eventual: lo creado hace un momento puede no estar todavía.
- **Carga inicial**: lo que ya existía antes de la réplica se copia de la API del publicador. Al arrancar con la réplica
  vacía, `CustomerReplicaLoader` (un servicio en segundo plano generado) lee `GET /api/v1/customers` página a página y
  escribe cada fila con `LastEventAt = UpdatedAt`, sin pisar lo que un evento haya traído más nuevo. Si la lista no
  cambió mientras la leía, quita también lo que el publicador ya no tiene. Nunca para el servicio: si el publicador aún
  no responde, reintenta unas veces y luego lo deja (la réplica se sigue llenando con los eventos).
  - Dónde está el publicador: el AppHost generado por `stratum aspire` añade `addresses.WithReference(customers)` (por
    eso hay que regenerarlo tras añadir la réplica). Fuera de Aspire: `Replicas:Customers:Url`.
  - Cuándo: `Replicas:Load` (o `Replicas:Customers:Load`) = `empty` (por defecto: con la réplica vacía, o cuando cambian
    los datos que copia), `always` (en cada arranque; también quita lo que ya no está) o `never`.
  - **Se recarga sola si cambian sus datos**: cada réplica recuerda con qué datos se cargó (una huella en la tabla
    `__StratumReplicas`, fuera del modelo de EF: no necesita migración). Si al arrancar no coinciden (un dato añadido,
    renombrado o con otro tipo), vuelve a leer el publicador y rellena las filas que ya tenía. Un servicio que se actualiza
    desde una versión anterior la recarga una vez.
  - Publicador con autenticación (1.6): con el Keycloak del sistema (`stratum identity keycloak`), el servicio se identifica con **un cliente suyo**, que solo
    vale para los servicios que lee: regenera el AppHost (`stratum aspire`) y ya está. Con otro proveedor: `ServiceIdentity:Authority`, `ClientId`,
    `ClientSecret` (y `Scope`, si lo pide). O `Replicas:Customers:Authorization` con la cabecera entera (`Bearer …`), que manda sobre lo anterior.
  - Volver a cargar a mano: en Development, `POST /_stratum/replicas/customers/customer/load`, o el botón **Cargar ahora** del
    Studio con el servicio arrancado.
- En el Studio: **Servicio → Mensajería → Réplicas de otros servicios**. Asistentes de IA: `add_replica` y `remove_replica`.

#### Apuntar a una réplica (`CustomerId:Customer`)

Con la réplica añadida, una propiedad puede apuntar a ella igual que a una entidad propia, también dentro de un tipo de
elemento:

```bash
stratum replica add ../customers Customer --fields "Name, Email" --path orders
stratum replica add ../catalog Product --fields "Name, Price" --path orders
stratum type update OrderLine --props "ProductId:Product, Quantity:int, UnitPrice:decimal" --path orders
stratum entity update Order --props "CustomerId:Customer, Lines:OrderLine[], Total:decimal, Status:OrderStatus" --path orders
```

- Se guarda el id (`guid`) y en `stratum.json` queda como `"replicaOf": "Customer"`. **Sin clave ajena**: la réplica llega
  por eventos y borrar en el otro servicio no se puede impedir ni propagar desde aquí.
- **Al crear y al modificar**, la API comprueba que el id está en la réplica: si no, 400 (vertical slice) o 422 (clean-ddd)
  con un mensaje que lo dice («No existe ningún Product con Id … en la réplica de Catalog»). Dentro de una lista
  (`Lines[].ProductId`), una sola consulta para todos los ids. Es consistencia eventual: lo creado hace un instante en el
  otro servicio puede tardar un momento en llegar.
- **Qué tiene que cumplir para poder elegirla** (1.3), leyendo la copia local, sin llamar al otro servicio:

  ```bash
  stratum rule set Booking.PlayerId --requires "Status = Active" --requires-message "El jugador no está activo: no puede reservar."
  stratum rule set OrderLine.ProductId --requires "State = OnSale|Draft and Stock >= 1"     # en cada línea de la lista
  stratum rule set Booking.PlayerId --requires none                                         # quitarla
  ```

  - Condiciones: `=`, `!=` (uno o varios valores con `|`), `>=` y `<=` para números, y varias a la vez con `and`. Valen los
    datos que guarda la copia: textos, sí/no y números. Un enum del otro servicio es su texto; si escribes un valor que no
    tiene, Stratum lo avisa y dice cuáles hay.
  - Se comprueba al crear, y al modificar **solo si la referencia cambia**: una reserva de un jugador que después se bloquea se
    puede seguir editando. Si no se cumple, 422 (clean-ddd) o 400 en su campo (vertical slice).
  - Los tests generados usan una fila que la cumple y prueban que otra que no la cumple se rechaza. Si en el otro servicio se
    cambia el nombre de ese dato, la condición lo sigue.
  - Si el otro servicio pide iniciar sesión, las filas que ya existían reciben un dato **nuevo** de la copia cuando este servicio puede identificarse ante él
    (con el Keycloak del sistema, al regenerar el AppHost); si no, hasta que cambian: el plan lo avisa, porque la condición las rechazaría.
  - En el Studio: la propiedad, **Solo se puede elegir un … si…**; en un cambio, **Diseño → + Regla de un dato**. Asistentes de
    IA: `set_rules` con `requires`.
- **En el backoffice** se elige con un buscador de la lista del servicio dueño (los productos de Catalog, a través del
  gateway), y en las tablas se ve su nombre. No sirve de filtro de la lista (el servicio no tiene esa relación).
- Los tests generados ponen una fila en cada réplica (`TestReplicas.Product`) y la usan en sus peticiones. Desde la
  0.81 la fila lleva valores de ejemplo en sus campos (`Name = "sample"`, `Active = true`, `Price = 1.5m`; un id que
  apunta a otra réplica del servicio, su fila de `TestReplicas`); cámbialos en `SeedTestData` (ver
  [Los tests generados y tus reglas](#los-tests-generados-y-tus-reglas-081)).
- No valen listas de ids de una réplica (`ManualIds:Manual[]`: usa una lista de elementos con su id), ni 1–1 ni
  comportamiento al borrar, ni dentro de un value object. Quitar una réplica a la que algo apunta da un error que dice qué.
- En el Studio: el tipo de la propiedad, grupo **Réplica de otro servicio**.

### Procesos entre servicios (`stratum process`) (1.6)

Lo que lleva varios pasos y puede quedarse a medias: «reservar → pagar → confirmar; si no se paga en 15 minutos, cancelar». Sin esto,
una reserva cuyo pago no llega nunca se queda pendiente para siempre y nadie se entera.

```bash
stratum process set BookingPayment --entity Booking --path bookings \
  --step "Payment: 15m -> Cancel(Reason=No se ha pagado a tiempo)" \
  --on "Payment: Payments.PaymentCaptured / Confirm -> completed" \
  --on "Payment: Payments.PaymentFailed / Cancel(Reason=Pago fallido: {Reason}) -> cancelled"
stratum process list --path bookings
stratum process show BookingPayment --path bookings
stratum process remove BookingPayment --path bookings
```

- **De quién es**: de una entidad de un servicio clean-ddd con mensajería, el que coordina (la reserva, el pedido). Empieza al crearla, o con una de
  sus operaciones (`--starts`). Los otros servicios no saben que existe: siguen publicando y escuchando sus eventos.
- **Los pasos** (`--step`): qué espera y cuánto. `"Payment: 15m -> Cancel(...)"` hace la operación al acabarse el tiempo y cancela el proceso (con
  ` -> OtroPaso` al final, sigue ahí); `"Payment: 15m"` lo marca como **atascado**; `"Payment"` espera sin límite (y el plan te avisa).
- **Qué lo mueve** (`--on`): una operación de la entidad, **la haga quien la haga** (la API, una persona, un handler tuyo), y a dónde lleva:
  `completed`, `cancelled` u otro paso. Con un evento de otro servicio delante, Stratum escribe el handler que la hace. Si ya tienes un handler tuyo
  que hace `Confirm`, pon solo la operación: se mueve igual. Los datos del evento van entre llaves (`{Reason}`), y con qué dato se encuentra la
  entidad se deduce (`BookingId`) o se dice (`Payments.PaymentCaptured@ReservaId`).
- **Deshacer** es una operación de la entidad (`Cancel`) que se publica: cada servicio deshace lo suyo al recibir su evento (devolver el dinero, soltar
  el hueco). El plan avisa si no se publica o si nadie la escucha.
- **Cómo se guarda**: una fila de `msg_processes` por cada uno, en la misma transacción que la entidad. El propio servicio vigila los tiempos (cada
  15 segundos, `Messaging:ProcessPollInterval`), también después de reiniciarse y con varias copias del servicio: solo una hace cada cosa. El primer
  proceso de un servicio necesita una migración.
- **Si algo falla**: lo que toca al acabarse el tiempo se reintenta (1, 5, 15 y 60 minutos) y después queda atascado, con el motivo. Un evento que llega
  tarde se anota y no cambia nada; uno que llega antes de tiempo se reintenta. Una operación que cambia el estado de la entidad y que el proceso no
  menciona lo termina: su tiempo ya no la toca.
- **Sin generar nada**: `Processes__BookingPayment__Payment=20m` cambia el tiempo, y `Processes__BookingPayment__IncludeExisting=true` lo empieza
  también para las que ya estaban esperando cuando se añadió (contando desde ese momento; por defecto, no se tocan).
- **Qué está pasando**: `stratum process running [--stuck]`, o en el Studio **Procesos → En marcha**: en qué paso está cada uno, hasta cuándo, qué le ha
  pasado, y **Intentarlo otra vez** para los atascados (`stratum process retry <Servicio> <id>`). Se lo pregunta a los servicios arrancados en tu
  ordenador (Development). En el servidor, con `stratum deploy monitoring on`, un panel de Grafana dice cómo acaban y cuántos se atascan.
- **En tus tests**, el reloj es tuyo: `factory.Services.GetRequiredService<ProcessClock>().RunDueAsync(DateTimeOffset.UtcNow.AddHours(1))`. Stratum genera
  uno por proceso que comprueba lo que pasa al acabarse el tiempo.
- En el Studio: **Procesos → Proceso nuevo** (lo rellena con las operaciones y los estados de la entidad), y en un cambio, **Diseño → + Proceso con tiempo
  límite**. Asistentes de IA: `set_process`, `remove_process` y `running_processes`.

#### Mapa de eventos (Studio)

Un resumen compacto del sistema, de solo lectura: una ficha pequeña por servicio (broker, cuántos eventos publica y escucha,
avisos) y una tabla con cada evento, quién lo publica, quién lo escucha y si llega (en rojo si hay un problema: contrato
desactualizado, nadie lo publica, brokers distintos). Si a quien escucha solo le falta copiar una regla o un ejemplo, o datos
nuevos que aún no usa, no es un problema: lo dice en gris, con **Actualizar copia** en la misma fila (1.3). Y cambiar una regla de
un dato que viaja en un evento actualiza también a quien lo escucha, como ya hacía cambiar el dato. Desde ahí, **Abrir diseñador** para cambiar las conexiones y
**Especificación AsyncAPI**.

#### Diseñador de eventos (Studio)

Cuando el sistema crece, **Mapa de eventos → Abrir diseñador** abre una ventana aparte (`/designer`) con un lienzo:

- **Paleta de servicios** a la izquierda: arrastra un servicio al lienzo para trabajar con él; **✕** en su tarjeta lo quita
  del lienzo (no borra nada). **+ Nuevo servicio…** y la papelera de cada tarjeta llevan al Studio (crear o eliminar un
  servicio, con su plan); al volver, el diseñador se actualiza.
- **Lienzo**: mueve las tarjetas por la cabecera, desplázate arrastrando el fondo y haz zoom con la rueda o con **−/+**;
  **Ajustar** encuadra todo. Las posiciones se guardan solas al mover (sin **Guardar**) en `stratum.designer.json`, en
  la carpeta del sistema, y el zoom y el desplazamiento en tu `~/.stratum/designer-views.json`: los diseñadores (este y
  el de entidades) se abren como los dejaste.
- **Conectar**: arrastra un evento hasta otro servicio. Cada entidad enseña sus eventos *posibles* en gris
  (`Created/Updated/Deleted` y sus operaciones): si conectas uno gris, se publica en el mismo paso (solo ese evento:
  `publishedEvents` en el `stratum.json`), y la mensajería se activa donde haga falta.
- **Desconectar**: pulsa una flecha (o una fila de *Escucha*) y **Desconectar**, la tecla **Supr**, o **×** en la fila.
  Tu handler se conserva.
- **Publicar / dejar de publicar**: pulsa un evento. Si alguien lo escucha, te avisa.

Los cambios se acumulan en **Cambios sin guardar** (cada uno con **↶** para deshacerlo) y debajo ves el plan de cada servicio
afectado. **Guardar y cerrar** aplica todo a la vez y cierra la ventana; si algún cambio no es posible, no se escribe nada.
**Descartar** cierra sin tocar nada. El Studio recoge los cambios solo.

Paquetes:

| Paquete | Qué hace |
| --- | --- |
| `Stratum.Messaging` | `IEventBus` (outbox), handlers `IIntegrationEventHandler<T>` que se ejecutan una vez por evento (inbox), reintentos con espera creciente y dead-letter, trazas de extremo a extremo y transporte en memoria. Sin dependencias de terceros. |
| `Stratum.Messaging.EntityFrameworkCore` | Outbox e inbox en la base de datos del servicio: el evento se guarda en la misma transacción que tus cambios, y el handler y su registro en el inbox también. |
| `Stratum.Messaging.Kafka` | Kafka con Confluent.Kafka: un topic por evento, un consumer group por servicio, commit tras procesar, topic `<topic>.dead-letter`, topics creados al primer uso. |
| `Stratum.Messaging.AzureServiceBus` | Azure Service Bus: un topic por evento, una suscripción por servicio, complete tras procesar y dead-letter nativo; funciona con el emulador de Aspire. |

#### Trazas de eventos (Studio)

Para comprobar que los eventos llegan: **Mapa de eventos → Trazas de eventos** (o **Ejecutar**) abre una ventana aparte
(`/traces`) que, cada 2 segundos, pregunta a los servicios arrancados qué han enviado y recibido, y lo junta por el id
de cada mensaje:

1. **Publicado** por el servicio (guardado en su outbox con el cambio que lo produjo).
2. **Aceptado por el broker** (Kafka, Service Bus o el de memoria), con los reintentos y el error si no lo acepta.
3. **Cada servicio que lo escucha**: procesado (con su handler y lo que tardó), reintentando, en dead-letter o ilegible,
   con el error. Con el mapa de eventos del sistema dice también lo que **no ha llegado**: un servicio arrancado que lo
   escucha y no lo ha recibido a los 30 segundos, o uno cuyo `stratum.json` lo escucha pero sin handler (sin recompilar).

Cada evento enseña su message id, correlation id y trace id, el payload, y enlaces a su traza en el dashboard de Aspire
(petición HTTP, SQL y tiempo de cada paso, con `aspire run` y la telemetría activada) y a su topic en Kafka UI. Se filtra
por texto, servicio y estado.

**Reintentar** y **enviar eventos de prueba** (0.38):

- **↻ Reintentar** aparece en los eventos con errores (un handler en dead-letter, uno que no lo ha recibido, o un envío al
  broker que se dio por perdido). El servicio que lo publicó vuelve a mandar **el mismo mensaje** (mismo id) desde su
  outbox: los handlers que ya lo procesaron lo ignoran (inbox) y los que fallaron lo ejecutan otra vez. Arregla antes la
  causa (el handler, la base de datos…). Funciona mientras el mensaje siga en el outbox (7 días).
- **Enviar evento de prueba** (arriba) publica un evento del servicio que elijas con los datos que escribas (vienen
  rellenos de ejemplo, con las reglas de validación). Recibe un EventId nuevo y pasa por el outbox y el broker, así que los
  servicios que lo escuchan lo procesan como uno real (también sus réplicas): sirve para probar un handler sin usar la API.
  **Enviar uno igual de prueba**, en el detalle de un evento, lo abre con sus datos para repetirlo o cambiarlo.

Cómo funciona:

- Cada servicio con mensajería expone, **solo en Development**, `GET /_stratum/messaging` (lo mapea `StratumWiring.g.cs`):
  sus últimos mensajes del outbox y de `msg_received`. El Studio los lee en el puerto de su `launchSettings.json`, el
  mismo con `aspire run` que con `dotnet run`.
  Desde 0.38 también `POST /_stratum/messaging/resend/{id}` (reintentar) y `POST /_stratum/messaging/publish` (evento de
  prueba: `{ "topic": "…", "payload": { … } }`); para tenerlos, pasa el servicio a 0.38 (`stratum upgrade`).
- `msg_received` es el diario de lo que recibe cada handler, **también los fallos** (el inbox solo guarda lo procesado, para
  no repetirlo). Se escribe aparte de la transacción del handler y, si falla, el mensaje se procesa igual.
- Los mensajes enviados y las filas del diario se borran a los 7 días (`Messaging:TraceRetention`); el diario se apaga con
  `Messaging:JournalEnabled=false`.
- Las métricas `stratum.messaging.sent`, `stratum.messaging.processed` (por resultado) y `stratum.messaging.process.duration`
  llegan al dashboard de Aspire con `Stratum.ServiceDefaults.OpenTelemetry`.

Al pasar un servicio a 0.35 (`stratum upgrade` o *Actualizar paquetes*), Stratum regenera su código generado y te recuerda
crear la migración de `msg_received` (**Datos y migraciones**, o `dotnet ef migrations add StratumMessagingJournal`).

#### Escenarios: flujos de negocio de punta a punta (0.66)

Las trazas enseñan lo que ha pasado; un **escenario** lo comprueba cuando quieras. Es un flujo de negocio escrito en
`scenarios/<nombre>.scenario.json` (va con el código del sistema): peticiones a la API, los eventos que tienen que
publicarse y qué servicios tienen que procesarlos. Se ejecuta contra el sistema arrancado (`aspire run`, en Development):

```json
{
  "name": "Pedido pagado",
  "description": "Un pedido nuevo llega a facturación y a notificaciones",
  "steps": [
    { "request": "POST orders /api/v1/orders", "as": "demo",
      "body": { "number": "A-{{$run}}", "total": 12.5 },
      "expect": 201, "capture": { "orderId": "$.id" } },
    { "event": "orders.order-created", "payload": { "id": "{{orderId}}" },
      "handledBy": ["billing", "notifications"], "within": "10s" },
    { "request": "GET orders /api/v1/orders/{{orderId}}", "expect": 200, "response": { "total": 12.5 } }
  ]
}
```

| Paso | Qué hace |
| --- | --- |
| `request` | `"MÉTODO servicio /ruta"` (o `gateway`), con `body`, `headers`, `as` (un usuario del realm de Keycloak: pide su token), `expect` (el código; por defecto, cualquier 2xx), `response` (el cuerpo esperado: basta con un subconjunto) y `capture` (`{ "orderId": "$.id" }`). |
| `publish` | Publica un evento de prueba (`payload`) desde el servicio que lo publica, como **Enviar evento de prueba** de las trazas. |
| `event` | Espera a que se publique un evento (por su topic o su clase) de **esta** ejecución, con su `payload` (subconjunto), y a que lo procesen los servicios de `handledBy` (por defecto, todos los que lo escuchan) antes de `within` (10 s). Un dead-letter lo hace fallar en el acto, con el error del handler. |
| `noEvent` | Que no se publique ese evento en `within` (5 s). |
| `wait` | Una pausa (`"2s"`). |

Variables: lo que guarda `capture` (`{{orderId}}`) y `{{$guid}}`, `{{$now}}`, `{{$today}}`, `{{$run}}` (distinto en cada
ejecución) y `{{$random}}`. Un valor que es solo `"{{x}}"` conserva su tipo (un número sigue siendo un número).

Cada ejecución lleva su propio trace id (cabecera `traceparent`): así el escenario reconoce sus eventos entre los demás, y
desde el resultado se abren en las **Trazas** (y en Aspire). Para que el trace id llegue también a lo que publican los
handlers, pasa los servicios a 0.66 (`stratum upgrade`). Para `as`, el realm necesita el cliente de los escenarios
(`<realm>-scenarios`, con contraseña: solo para desarrollo), que se añade al regenerar el AppHost (`stratum aspire`).

```bash
stratum scenario list                              # los escenarios, con sus problemas
stratum scenario check [nombre]                    # comprobarlos frente al modelo (servicios, topics, usuarios…)
stratum scenario run [nombre...] [--report junit.xml]   # ejecutarlos; sale con 1 si alguno falla
stratum scenario new "Pedido pagado"               # uno nuevo con un primer paso del sistema
```

En el Studio, **Escenarios**: la lista con el estado de cada uno, el editor (Monaco) con un esquema hecho del sistema
(sugiere servicios, rutas, topics y usuarios, y marca lo que no existe mientras escribes), **Ejecutar** y **Ejecutar
todos** con el resultado de cada paso según ocurre, y el enlace a sus trazas. En las **Trazas**, **Guardar como
escenario** convierte la cadena de eventos de una petición en un escenario. El asistente y los agentes por MCP tienen
`scenario_list`, `scenario_run` y `scenario_write`.


### AsyncAPI

```bash
stratum events asyncapi                    # asyncapi.yaml en la carpeta del sistema (-o eventos.json para JSON)
```

Especificación AsyncAPI 3.1 de los eventos del sistema, sacada de los `stratum.json` como el mapa de eventos: un channel por
topic, la operación `send` del servicio que lo publica y una `receive` por cada servicio que lo escucha, el esquema de los
datos tal como viajan (camelCase) y las cabeceras de `Stratum.Messaging`. Sirve para AsyncAPI Studio, generadores de
clientes o para que otros equipos sepan qué pueden escuchar. En el Studio: **Mapa de eventos → Especificación AsyncAPI**.

### `Idempotency-Key` en la API

Todos los servicios lo tienen (`Stratum.ServiceDefaults`): un cliente que manda `POST`/`PUT`/`PATCH`/`DELETE` con la cabecera
`Idempotency-Key` puede reintentar sin miedo (timeout, doble clic). La primera petición se ejecuta y su respuesta se guarda;
los reintentos con la misma clave reciben la misma respuesta con `Idempotent-Replayed: true` sin volver a ejecutarse.

- La misma clave con otra petición → 422. Un reintento mientras la primera sigue en curso → 409.
- Solo se recuerdan las respuestas correctas: tras un 400 o un 500 el reintento se ejecuta de nuevo.
- Las claves son por usuario (cabecera `Authorization`) y duran 24 h (`Idempotency:Expiration`).
- Se guardan en `IDistributedCache`, en memoria por defecto; con varias instancias registra Redis
  (`AddStackExchangeRedisCache`) para compartirlas.
- Sin cabecera, nada cambia.

## Especificación e historias de usuario (`stratum spec`)

```bash
stratum spec                 # en la carpeta de un servicio, o en la del sistema (todos + docs/sistema.g.md)
stratum spec --dry-run
```

Cuenta el servicio para personas y para otros modelos, en español, en su carpeta `docs/`:

- `especificacion.g.md` (de Stratum): lo que hace el servicio, sacado de `stratum.json`. Entidades con sus reglas
  (obligatorio, longitudes, valores de los enumerados, referencias), API con sus respuestas y un ejemplo de cuerpo,
  operaciones con su evento y dónde va su regla, eventos que publica (con sus datos) y que escucha, y dónde va cada cosa.
- `contexto.md` (tuyo): para qué sirve, roles, glosario y decisiones. Lo que no está en el modelo.
- `historias/ORD-01-order.md`, `ORD-06-order-ship.md`, `SHI-02-recibe-orders-order-shipped.md`… (tuyas): una por
  entidad, operación y evento que escucha. Traen los criterios de aceptación en Gherkin (`# language: es`) de lo que el
  código ya garantiza y dejan «por completar» el rol, el beneficio y las reglas de negocio.
- En la carpeta del sistema, `docs/sistema.g.md`: los servicios y los eventos entre ellos, con un diagrama Mermaid.

Una vez creada, **cada cambio del modelo la mantiene al día**: el plan regenera la especificación y crea la historia de
las operaciones y suscripciones nuevas (con el siguiente número). Las historias y el contexto no se tocan nunca.

En el Studio: **Especificación** (del servicio y del sistema), con la vista previa de cada archivo y un botón para
generarla. Para los modelos: `AGENTS.md` les manda a `docs/`, y el servidor MCP tiene `get_specification`,
`generate_docs` y el prompt **implement_story** (lee una historia, pregunta lo que falte, cambia el modelo si hace falta e
implementa las reglas con sus tests).

### Historias: desarrollo guiado por la especificación (0.85)

Cada historia de `docs/historias` (las que crea `stratum spec` y las tuyas) pasa por cuatro pasos, y Stratum sabe en cuál
está cada una sin que tengas que acordarte:

1. **Historia** (tuya): la narrativa (como/quiero/para), las **reglas de negocio** (`- [ ]` / `- [x]`) y los
   **escenarios** en Gherkin. Lo que queda «por completar» (o un `_(…)_` sin rellenar) es un hueco: es un borrador.
2. **Plan de modelo** (de Stratum, sin IA): lo que la historia necesita en el modelo, como comandos de Stratum en su
   sección `## Modelo`, uno por línea y sin `--path`. `stratum story plan` ejecuta cada uno con `--dry-run` y dice cuáles
   ya están (✔) y cuáles faltan (+); con `--apply` aplica los que faltan y la historia pasa a **planificada**.
3. **Tareas** (tu código): los archivos tuyos que la historia nombra entre comillas invertidas en `## Para implementarla`
   (la regla de una operación, un handler, una tarea programada, el `EnsureInvariants` del agregado) y las líneas de
   `## Tareas`. Una tarea de archivo se marca sola cuando deja de ser el esqueleto que creó Stratum.
4. **Verificación**: cada escenario con lo que lo comprueba. Los que garantiza el código generado (CRUD, validación,
   inbox…) ya cuentan; los tuyos, con un test que lo diga:

   ```csharp
   [Fact]
   [Trait("Escenario", "BOO-07 · Una reserva que se solapa")]
   public async Task AnOverlappingBookingIsRejected() { … }
   ```

   `stratum story check BOO-07 --run` ejecuta esos tests (`dotnet test` con filtro) y, si todo pasa y no quedan tareas
   ni huecos, la marca **verificada**. Si una verificada deja de pasar, vuelve a implementada.

```bash
stratum story list                                   # por estado: tareas hechas, escenarios con test, huecos
stratum story show BOO-07                            # sus cuatro pasos
stratum story new "Reservar una pista" --path bookings --as jugador --want "…" --so "…"
stratum story plan BOO-07 [--apply]                  # el modelo que pide
stratum story check [BOO-07] [--run]                 # sus escenarios (en el CI: sale con 1 si alguna no pasa)
stratum story status BOO-07 en-curso                 # borrador, planificada, en-curso, implementada
```

Los estados: **borrador** (con huecos), **planificada** (el modelo ya tiene lo que pide), **en curso**, **implementada**
y **verificada** (solo la pone `check --run`). Stratum guarda el estado en la línea `**Estado:**` de la historia y sugiere
el siguiente según lo que ve.

En el Studio, **Historias** (en Sistema): a la izquierda, las historias por estado; a la derecha, la abierta con sus
cuatro pasos: sus huecos, reglas y escenarios (y un editor para cambiarla), su plan con **Ver el plan** y **Aplicar al
modelo**, sus tareas con el archivo de cada una, **Implementar con el asistente** (le deja escrita la petición), y
**Comprobar historia**, que ejecuta los tests. No hace falta IA para nada de esto; el asistente del Studio usa las mismas
herramientas sin MCP. Para un asistente en tu editor (Claude Code, Copilot, Cursor), el servidor MCP tiene `story_list`,
`story_get`, `story_new`, `story_plan`, `story_check` y `story_status`, y el prompt **implement_story** sigue los cuatro
pasos.

### Cambios: spec-driven como OpenSpec, en español (0.86)

Una historia es de un servicio; un **cambio** es del sistema: puede tocar varios servicios o crear uno nuevo, así que
sirve también con el sistema vacío. Sigue el modelo de [OpenSpec](https://github.com/Fission-AI/OpenSpec) (separar lo
que el sistema hace hoy de lo que estás cambiando) con el formato de Stratum. Cada cambio es una carpeta de
`docs/cambios/` con cuatro archivos, todos tuyos:

| Archivo | Qué lleva |
|---|---|
| `propuesta.md` | El título (`# CAM-03 · …`), el **Estado**, los **Servicios** que toca, por qué y qué cambia. |
| `requisitos.md` | Un requisito por sección (`## R1 · título`), con su `**Servicio:**`, lo que debe hacer (si quieres, `CUANDO …, EL SISTEMA DEBE …`) y al menos un escenario Gherkin. |
| `diseno.md` | `## Modelo`: los comandos de Stratum bajo el servicio que tocan (`### bookings`), sin `--path`; un servicio nuevo, con `stratum new … -o carpeta` bajo `### sistema`. `## Decisiones`: lo que Stratum no decide por ti. |
| `tareas.md` | Lo que hay que escribir a mano (`- [ ] R1 · …`, con el archivo entre comillas invertidas si lo hay). Al aplicar el diseño, Stratum añade en `## Del plan` los archivos que crea (la regla de una operación, un handler, una tarea), y cada uno se marca solo cuando deja de ser el esqueleto. |

```bash
stratum change new "Reservar y pagar una pista" --services bookings,payments --why "Hoy se reserva sin pagar."
stratum change analyze CAM-01            # coherencia, sin IA: huecos, requisitos sin escenario o sin servicio, escenarios sin test…
stratum change plan CAM-01 [--apply]     # el diseño en cada servicio; con --apply, aplica y añade sus tareas
stratum change task CAM-01 "R1 · …"      # marca una tarea tuya (--undo para desmarcarla)
stratum change check CAM-01 [--run]      # un test por escenario con [Trait("Escenario", "CAM-01 · título")]
stratum change archive CAM-01            # solo verificado: los requisitos pasan a docs/specs/<servicio>.md
stratum change list [--all]              # por estado (con --all, también los archivados)
stratum change prompt CAM-01             # el prompt para tu Claude Code o Copilot (con el MCP de Stratum)
```

`check --run` ejecuta los tests de los escenarios en cada servicio y, si todo pasa y no quedan tareas ni huecos, lo marca
**verificado**. Al **archivarlo**, cada requisito se escribe en la **spec viva** de su servicio (`docs/specs/bookings.md`:
lo que el servicio hace hoy; uno con el mismo título sustituye al anterior) y la carpeta pasa a
`docs/cambios/archivo/<fecha>-CAM-01-…`.

En el Studio, **Cambios** (en Sistema; sustituye a Historias en el menú, que sigue en su página): la lista por estado,
y el cambio abierto con sus cinco pasos y una pestaña por parte (**Propuesta**, **Requisitos**, **Diseño**, **Tareas**,
**Verificación** y **Spec viva**). Cada archivo se edita en un editor grande con vista **Editor**, **Dividido** (con la
vista previa al lado) o **Vista previa**, y Ctrl S guarda; **Abrir en ventana** lo saca a una ventana propia, sin menú,
como el código. **Diseño** tiene **Ver el plan** y **Aplicar al modelo**; **Tareas** se marcan con un clic;
**Verificación** tiene la coherencia y **Comprobar el cambio**.

Desde la 0.87:

- Un `stratum new` en el diseño (bajo `### sistema`) mete el servicio nuevo en el AppHost del sistema al aplicarlo
  (`stratum aspire`, con el nombre que ya tenga el sistema), sin pasos a mano.
- La coherencia avisa de un comando de un servicio (`add entity`, `relation`, `replica`…) puesto bajo `### sistema`, y
  señala los títulos con espacios delante (Stratum los lee igual).
- **Ver el plan** dice cuántos comandos fallarían, en lugar de dar el plan por bueno.
- **Archivar**, si aún no se puede, dice qué le falta (huecos, tareas sin marcar, escenarios sin test o sin ejecutar);
  `stratum change archive` también.
- El diseñador de eventos dibuja las suscripciones de las réplicas (con línea discontinua y la etiqueta «réplica»); se
  quitan en Mensajería, quitando la réplica.

Desde la 0.88:

- **Ver el plan** aplica los comandos en orden sobre una copia temporal del sistema (sin `bin`, `obj` ni `.git`) y la
  tira: lo que enseña es lo que pasará al aplicar. Un comando que necesita otro anterior (el `lifecycle` después de su
  propiedad de estado, la suscripción a un servicio que el cambio crea) ya no sale como fallo, y tu sistema no cambia.
  También dice cuántas tareas añadirá.
- Un servicio puede salir más de una vez en `## Modelo` (`### bookings`, `### sistema`, `### payments`, otra vez
  `### bookings`): cada bloque se ejecuta en su sitio.
- Aplicar dos veces no cambia nada: `entity operation add` de una operación que ya está igual no hace nada (y si es
  distinta, lo dice así).
- La carpeta del otro servicio de `subscribe` y `replica add` se busca desde la carpeta del sistema, se lance desde
  donde se lance (el Studio, otra carpeta).

Desde la 0.89, **el diseño se hace sin escribir comandos**. En **Cambios › Diseño**, la vista **Lista** enseña lo que
el cambio añade al modelo, agrupado por servicio y en palabras («Acción Refund en Payment · pide Reason (texto) · avisa
a otros servicios»), con su orden y un ✕ para quitar cada paso. Los botones abren un formulario en un panel lateral:

| Botón | Qué añade |
|---|---|
| **+ Servicio nuevo** | Un servicio (nombre, carpeta, cómo se organiza el código y si habla con otros servicios). |
| **+ Entidad** · **+ Dato** | Una entidad con sus datos, o datos nuevos en una que ya existe (tipo de una lista, opcional o no). |
| **+ Lista de valores** · **+ Valor compuesto** | Un enumerado (para estados, categorías) o un objeto de valor (importe y moneda…). |
| **+ Acción** | Una operación: los datos que pide, de qué estado a cuál pasa (también a un estado nuevo) y si avisa a otros servicios. |
| **+ Regla de un dato** | Mínimo y máximo, o longitud y formato. |
| **+ Avisar de cambios** · **+ Escuchar un evento** · **+ Copia de otro servicio** | Publicar altas, cambios y bajas; escuchar un evento de otro servicio (con tu handler); una réplica, o cambiar qué datos guarda una que ya tienes (1.3). |

Cada formulario escribe en `diseno.md` los comandos que tocan, en el orden en que se aplican y bajo el servicio que
tocan (y activa la mensajería si hace falta). La vista **diseno.md** enseña lo mismo como comandos, para git, la CLI y
el MCP, y `stratum change show` también lo cuenta en palabras.

Desde la 0.90, **el Studio entero trabaja dentro de un cambio** (modo cambio). En **Cambios › Diseño › Otras formas**,
**Editar en el Studio** abre las pantallas de siempre (entidades, datos, reglas, estados…) sobre el modelo tal como lo deja el diseño
del cambio, calculado sobre una copia del sistema. Una barra ámbar recuerda en qué cambio estás:

- **Guardar en CAM-NN** (en lugar de «Revisar y aplicar») enseña en palabras lo que cambias y guarda el modelo entero
  del servicio en el cambio (`docs/cambios/CAM-NN-…/modelo/<servicio>.json`). En el diseño queda un solo paso,
  `stratum model apply --from …` (o `stratum new --from …` para un servicio que crea el cambio), que la lista cuenta en
  palabras. Guardar otra vez sustituye ese paso, no lo repite.
- **Conexiones** abre el diseñador de eventos con el mismo modelo: conectar un evento lo guarda en el cambio.
- Tu sistema no cambia hasta **Aplicar al modelo** en el cambio. **Salir del modo cambio** vuelve al sistema tal cual.

Fuera del Studio, `stratum model apply --from <stratum.json> [--path <servicio>] [--dry-run]` aplica un modelo entero a
un servicio, con el mismo plan que el resto de comandos.

Desde la 0.94, cada cambio dice arriba **qué hacer ahora**: una sola cosa, la primera que falta (completar la propuesta, un
requisito, el diseño, aplicarlo, un archivo por escribir, un test, comprobar, archivar), con el botón que lleva a ella. También
sale en `stratum change show`, en la línea «Ahora».

Los **requisitos se escriben con un formulario**: título, servicio, «Cuando…», «…el sistema debe» y los escenarios (Dado,
Cuando, Entonces, una cosa por línea). La lista escribe `requisitos.md` siempre bien formado, y deja editar, ordenar y quitar;
cada requisito conserva su número. La vista `requisitos.md` sigue ahí para escribirlo a mano. Si algo quedó mal escrito (´´´ en
vez de ```` ``` ````, un bloque sin cerrar, el servicio fuera de su requisito), Stratum lo dice y lo arregla con un botón.

**Deshacer un cambio aplicado** (0.96): en **Diseño › Deshacer el cambio…**, o `stratum change undo <ID>` (sin `--apply`, solo
dice lo que haría). El sistema vuelve a estar como antes de aplicarlo y el cambio se queda, con su diseño, para corregirlo.

- Si un archivo tiene código tuyo, lo dice y te pide permiso (`--force`): guarda una copia en la carpeta del cambio,
  en `codigo-guardado-…`.
- No deja deshacerlo si después has cambiado el mismo modelo o si otro servicio usa lo que desaparecería: dice qué hay
  que deshacer antes.
- Lo necesario se guarda al aplicar, en `~/.stratum/undo` de ese equipo. Los cambios aplicados con versiones anteriores, o
  en otro equipo, se deshacen con git. Al archivar un cambio, ya no se puede deshacer.
- Las bases de datos y las migraciones no se tocan: si ya creaste una migración, crea otra después de deshacer.

Desde la 0.95, **los handlers y los tests se pueden escribir con un formulario**:

- **Un handler** (Tareas › **Con formulario**): crear algo o ejecutar una acción, de dónde sale cada dato (el evento, la copia
  local, un valor o un texto con datos entre llaves, `{StartAt:dd/MM/yyyy}`), qué hacer si el evento llega repetido y qué
  hacer si falta algo. Stratum escribe el handler y la consulta del repositorio que necesita.
- **Un test** (Verificación › **Crear test**): viene relleno con lo que dice el escenario. Lo que no se puede saber queda
  por escribir, y el test falla diciendo qué falta.

Desde la 0.97, el test también se rellena cuando el escenario parte de **la API**: se crea o se modifica algo («se da de alta un
jugador con nivel 9») o se le pide una acción («se da de baja»). El test lleva antes la entidad al estado del «Dado» con sus
acciones, y comprueba la respuesta, lo guardado y, si se rechaza, que no se ha guardado nada.

**¿Compila todo?** (0.98.1) Al aplicar un cambio, Stratum compila los servicios que toca **y los que escuchan sus eventos**,
con sus tests. Un dato nuevo en un evento suele romper los tests de otro servicio, y así se ve en el momento:

- El **plan** ya avisa antes de aplicar: qué evento o petición gana datos y qué archivos tuyos los crean.
- Después, el cambio enseña cada error con su archivo y su línea, y «Ahora: …» empieza por ahí.
- Si a una llamada solo le faltan datos opcionales, **Escribir los null** la completa: ves el antes y el después, y nada se
  escribe hasta que pulsas. Si el dato es obligatorio, el valor lo pones tú.
- **Compilar y pasar los tests** hace la comprobación completa. Si la última ha salido mal, archivar pregunta antes.
- Se desactiva en esa misma tarjeta («Comprobarlo siempre después de aplicar un cambio»).

```bash
stratum change build CAM-07            # compila lo que toca y a quien lo escucha
stratum change build CAM-07 --test     # y pasa los tests
stratum change build CAM-07 --fix      # escribe los null que ofrece
stratum clean                          # borra bin y obj de todo el sistema
```

Los tests nuevos de un escenario que recibe un evento usan `TestEvents` (`TestEvents.BookingConfirmed(Id: id)`), que Stratum
regenera: un dato nuevo del evento no los rompe. Y la carpeta del sistema lleva su `global.json`, para que todo use el mismo
.NET. Si aun así los paquetes se restauraron con otra versión (`NullReferenceException` en `ResolvePackageAssets`), Stratum lo
dice y ofrece limpiar. Asistentes de IA: `spec_change_build`.

**Reglas de arquitectura** (0.99, `stratum rules`). Decisiones que se cumplen solas: están en `stratum.rules.json`, en el
repositorio, con su porqué. Un cambio que rompe una **no se aplica**, y los asistentes de IA las leen antes de escribir.

```bash
stratum rules init                                        # las recomendadas: círculos (avisa), aislamiento y capas
stratum rules add only notifications bookings,payments --because "Avisar no decide nada"
stratum rules add never clubs players                     # clubs no puede depender de players
stratum rules add forbid AutoMapper --because "Los mapeos se escriben"
stratum rules add private Email,Phone                     # no salen en ningún evento
stratum rules allow A4 notifications --because "Lo pide la CAM-09"   # una excepción, con su motivo
stratum rules                                             # todas, y lo que rompe cada una
```

Un servicio **depende** de otro si escucha sus eventos o copia sus datos. Las reglas miran el modelo, los proyectos (`.csproj`)
y los `using` del código; no miran las llamadas HTTP que escribas a mano. Con `--warning`, una regla avisa y no para nada.

**Un solo veredicto** (0.99, `stratum check`). ¿Está bien el sistema? Lo haya escrito una persona o una IA: el código generado es
el de sus modelos, se cumplen las reglas, los contratos de eventos casan y cada requisito tiene su test (los ya entregados
también: si uno pierde su test, es un error). `--test` compila además todos los servicios y pasa sus tests. En el Studio,
**Comprobar**; en el CI del sistema va solo, y en cada pull request sale en el comentario del plan.

```bash
stratum check              # rápido: no compila
stratum check --test       # y además compila y pasa los tests de todos los servicios
stratum check --markdown   # para pegarlo en un pull request
```

**Un dato que no se puede repetir** (0.97): marca **No se puede repetir (único)** en la regla del dato (Diseño › Regla de un dato,
o en la propiedad), o `stratum rule set Player.Email --unique`. Stratum lo comprueba antes de guardar (422; en vertical slice, 400), crea
un índice único y da a cada fila de los tests un valor distinto. Vale para textos y enteros; un email único se guarda en
minúsculas. Pide una migración, que fallará si ya hay valores repetidos. En las relaciones, usa 1–1.

En la terminal, `stratum handler <Entidad.Evento>` y `stratum change test <ID> "<escenario>"`: sin `--apply`, solo lo enseñan.

**El asistente del Studio también los escribe** (botones **Asistente** en cada tarea y **Escribir los tests con el
asistente**). Stratum comprueba que el archivo compila antes de enseñártelo, y solo se guarda si pulsas **Guardar el
archivo**. Escribe únicamente código de tus servicios, nunca los `*.g.cs`. Sin clave de API, **Copiar el prompt de los tests** lo
prepara para tu Claude Code.

En **Tareas** y en los tests, cada archivo se abre con tu editor o con el de Stratum (**Abrir en Stratum**), directamente en ese archivo.

Desde la 0.92, el diseño se hace **de principio a fin con formularios**, y se puede corregir:

- Los botones van en orden: servicio, datos, lo que se puede hacer, y con otros servicios. Si el cambio crea un servicio,
  la pestaña marca por cuál seguir, y los formularios lo traen ya elegido.
- Cada paso tiene **Editar**, que abre su formulario relleno y lo cambia en su sitio. Si cambias un nombre (una acción,
  una lista, un dato…), los pasos que lo usaban cambian con él. Al quitar un paso, Stratum dice cuáles lo usan.
- Los estados de una entidad van en **un solo paso**, que también se edita entero.
- Mientras a un formulario le falte algo, dice qué, junto al botón.
- Stratum avisa de lo que es válido pero no tiene sentido: una acción que no cambia el estado, un estado al que no se
  llega, un nombre con una errata o comandos fuera de `## Modelo` (con un botón para llevarlos dentro). Sale en la lista y
  en `stratum change analyze`.

En **Tareas**, las del plan dicen si están «por escribir» o «hechas» y se avisa de las reglas de acciones que ya no
existen. Si un servicio no compila, **Comprobar el cambio** enseña el primer error.

Al quitar un paso, los que lo usan se siguen en cadena (0.93): quitar una lista incluye la entidad que la usa y las acciones de
esa entidad.

Desde la 0.91, **la IA propone el diseño a partir de los requisitos**. En **Cambios › Diseño**, **Otras formas de hacer el diseño ›
Proponer el diseño con IA** tiene dos caminos:

- **Pedírselo al asistente** (con tu clave de API de Claude o con Copilot): lee los requisitos y el modelo, prueba los
  pasos sobre una copia, corrige los que fallan y te enseña la propuesta en palabras, requisito por requisito, como un
  plan con **Aplicar**. Al aplicarla, los pasos se añaden al diseño y la pestaña se recarga.
- **Copiar para Claude Code** (con tu cuenta Pro o Max, sin clave de API): copia el prompt `propose_design` para
  pegarlo en Claude Code con el MCP de Stratum (`stratum mcp config`). Cuando apruebas la propuesta, la añade al diseño.

Una propuesta se comprueba siempre sobre una copia del sistema, después del diseño que ya tiene el cambio: cada paso
sale en palabras con ✓ o ✕ y su error. Si algún paso falla, no se añade nada. Si todo funciona, los pasos van al final
de `## Modelo` (agrupados por servicio), y las decisiones y el porqué de cada paso a `## Decisiones`. Los pasos que ya
están en el diseño no se repiten, y tu sistema no cambia hasta **Aplicar al modelo**.

Lo mismo desde la línea de comandos, con la propuesta en un JSON:

```bash
stratum change propose CAM-04 --from propuesta.json            # la comprueba, sin escribir nada
stratum change propose CAM-04 --from propuesta.json --apply    # la añade al diseño si ningún paso falla
```

```json
{
  "steps": [
    { "service": "payments", "command": "stratum enum update PaymentStatus --values \"Pending, Captured, Failed, Refunded\"", "why": "R2 · un pago devuelto queda Refunded" },
    { "service": "bookings", "command": "stratum subscribe payments Payment.Refunded", "why": "R3 · la reserva muestra la devolución" }
  ],
  "decisions": "La devolución la decide payments al recibir BookingCancelled."
}
```

Para la IA: el servidor MCP tiene `spec_change_list`, `spec_change_get`, `spec_change_new`, `spec_change_plan`,
`spec_change_model` (el modelo de cada servicio tal como lo deja el diseño), `spec_change_design` (comprueba y añade
una propuesta de diseño),
`spec_change_analyze`, `spec_change_check`, `spec_change_task` y `spec_change_archive`, y los prompts **implement_change** y **propose_design**.
**Copiar para Claude Code** deja en el portapapeles el prompt del cambio: pégalo en tu Claude Code (con tu cuenta, Pro o
Max) con el MCP de Stratum configurado (`stratum mcp config`). Stratum no inicia sesión en tu cuenta de Claude: el
asistente integrado del Studio sigue usando una API key o GitHub Copilot.

## MongoDB (1.1)

La base de datos se elige por servicio, con la primera entidad, así que en un sistema pueden convivir PostgreSQL, SQL Server y MongoDB:

```bash
stratum add entity Product --props "Name:string, Price:Money, Images:ProductImage[]" --db mongodb --path catalog
```

En el Studio: **Datos y migraciones → Base de datos → MongoDB**. Encaja cuando lo que guardas es un documento con sus listas y objetos
dentro (un catálogo, un perfil, un formulario). Si tus datos se cruzan entre sí o necesitas informes, PostgreSQL sigue siendo la opción por defecto.

- **Igual que con las demás**: la API, la búsqueda y el orden, `If-Match`, los datos únicos, el outbox y el inbox (el dato y su evento
  se guardan juntos o no se guarda ninguno), las réplicas, el historial de cambios y los tests con SQLite en memoria.
- **Los objetos van dentro del documento**: los value objects, los tipos y las listas de tipos son objetos y arrays, no tablas. Dos
  entidades no pueden compartir la misma instancia de un value object: cópiala (`price with { }`).
- **No hay migraciones.** Al arrancar, el servicio crea las colecciones y los índices que falten (`Database:MigrateOnStartup=false` lo
  quita). Si un cambio afecta a los documentos que ya existen (un campo obligatorio nuevo, un renombrado), el plan te da el
  `updateMany` que tienes que ejecutar antes: EF Core no lee un documento al que le falta un campo obligatorio.
- **Necesita un MongoDB en modo réplica**, porque las transacciones solo existen ahí. El del AppHost y el de `compose.yaml` ya lo son
  (de un solo nodo, sin contraseña y solo para tu máquina). MongoDB Atlas también lo es.
- **Todavía no**: el monolito modular, `stratum deploy` (el contenedor de desarrollo no tiene contraseña), «Ver datos» en Bases de datos,
  el borrado en cascada y las listas de enumerados. Stratum lo dice en vez de generar algo que falle.

El proveedor de EF Core de MongoDB cambia cosas en versiones menores: Stratum fija la suya (10.1.0) y la prueba
`node scripts/mongodb-test.mjs` lo comprueba todo contra un MongoDB de verdad antes de subirla.

## Leer un sistema que ya existe (`stratum adopt`) (1.4)

Lee un sistema .NET que **no se hizo con Stratum** y dice qué servicios tiene, qué guardan, cómo se hablan y qué no cuadra. En el Studio, **Sistema existente**; en la terminal:

```bash
stratum adopt C:\repos\mi-tienda                       # el resumen: no escribe nada
stratum adopt C:\repos\mi-tienda --service Pedidos     # el detalle de uno, con archivo y línea
stratum adopt C:\repos\mi-tienda --save                # lo guarda en adopted/ de tu sistema de Stratum, para verlo en el Studio
stratum adopt show MiTienda · refresh MiTienda · remove MiTienda
```

**Solo lee.** No compila, no restaura paquetes, no ejecuta nada y no escribe nada en ese sistema (si le pides que guarde algo dentro, se niega). Por eso funciona con código que en tu equipo no compila o con paquetes privados. Lo guardado va a `adopted/`, fuera de git, y nunca lleva cadenas de conexión: de la base de datos, solo el nombre.

Qué lee:

- **Servicios**: los proyectos que arrancan, sus puertas de entrada (YARP, Ocelot o un BFF), las webs y quien da la identidad. En un monolito, sus módulos (`Modules/<X>`). Los tests, las herramientas y las apps de escritorio o de móvil se quedan fuera, y dice cuáles.
- **API**: controladores, minimal APIs (con sus grupos, aunque estén en otro método u otro archivo), Carter, FastEndpoints y gRPC.
- **Datos**: Entity Framework (también lo que solo dice su configuración, como los datos privados y los tipos incluidos), MongoDB y Marten.
- **Eventos**: MassTransit, NServiceBus, Rebus, CAP, Wolverine, Dapr, Kafka, Azure Service Bus y los buses propios. Sigue el evento por tus métodos hasta el bus, se llamen como se llamen.
- **Llamadas**: HttpClient, Refit y gRPC, y qué servicio responde a cada una.

Cada cosa lleva **su archivo y su línea**. Lo que se ve tal cual no lleva marca; lo que se deduce dice «deducido»; y lo que no se entiende se dice en **Sin entender**, no se inventa. Ahí salen también las cosas que no se leen: las consultas SQL escritas a mano, los sistemas que guardan hechos (event sourcing) o las clases que vienen de un paquete.

**Qué no cuadra** compara unos servicios con otros: un evento que espera un dato que no le envían, uno que nadie publica o que nadie escucha, dos copias de un evento con distinto nombre completo (con MassTransit no llega), servicios que comparten base de datos o que se llaman el uno al otro. Solo compara lo que hay en la carpeta: si otro repositorio publica un evento, no lo ve.

**Qué podría generar Stratum** de cada servicio: los endpoints con la forma de los suyos (listar, leer, crear, cambiar y borrar una entidad) y los datos que tienen tipo en Stratum; el resto, a mano, con el motivo. Es una cuenta, no una promesa: no mira lo que hace cada endpoint por dentro.

### Con una IA (opcional)

Leer no usa ninguna IA. Para lo que ha quedado sin entender, en **Sin entender** eliges las líneas, ves **el texto exacto que se mandaría** (esas líneas, con 8 antes y 8 después; lo que parece una contraseña va tapado) y lo llevas al asistente del Studio: no sale nada de tu equipo hasta que pulsas Enviar. También puede hacerlo Claude Code u otro asistente con el [servidor MCP](#asistentes-de-ia-stratum-mcp) (`adopt_system` y `adopt_suggest`).

La IA tiene que citar el archivo, la línea y el código, y Stratum comprueba que existe: si se lo inventa, no lo acepta. Lo que propone no entra en la lectura hasta que pulsas **Aceptar**, y después sigue marcado como «lo dice la IA». Si vuelves a leer el sistema y esa línea ha cambiado, la propuesta se quita.

Si el código es de tu empresa, comprueba antes que puedes mandarlo.

### Copiar un servicio a Stratum (`stratum adopt copy`) (1.5)

De un servicio leído, Stratum hace **su copia en tu sistema**, sin tocar el original. En el Studio, **Sistema existente › Copiar**; en la terminal:

```bash
stratum adopt copy MiTienda Pedidos              # cómo quedaría: no escribe nada
stratum adopt copy MiTienda Pedidos --apply      # lo crea (--name, --db, --broker, --architecture, --to)
stratum adopt tasks MiTienda Pedidos             # lo que queda por pasar a mano
stratum adopt tasks MiTienda Pedidos --task T3   # una tarea, con su código original
stratum adopt load MiTienda Pedidos --original http://localhost:5101 --copy http://localhost:5201
stratum adopt compare MiTienda Pedidos --original http://localhost:5101 --copy http://localhost:5201
```

**Qué pasa solo**: las entidades con sus datos, las relaciones, las listas de valores, los tipos incluidos (una dirección, las líneas de un pedido), las reglas escritas en el código (obligatorio, longitud, rango, único), los endpoints de listar, leer, crear, cambiar y borrar, y los eventos que coinciden con los de Stratum. Las acciones (`POST /pedidos/{id}/cancelar`) quedan como operaciones: la puerta la hace Stratum y su lógica es una tarea.

**Qué cambia**, y te lo dice antes de crear nada:

- Las entidades se identifican con un **Guid**. El identificador que tenían se guarda en `OriginalId`, que es único: sirve para comparar y para saber de dónde viene cada fila. Cuando ya no te haga falta, quítalo como cualquier otro dato.
- Las rutas son las de Stratum (`/api/v1/…`). El plan enseña cuál corresponde a cuál.
- Los eventos van por Kafka o Azure Service Bus. Si el original usa RabbitMQ, los de uno no llegan al otro.
- Un texto sin longitud en el original admite 4000 caracteres (en Stratum, lo normal son 200).

**Lo que queda a mano** sale como tareas, cada una con el código original: el método, quien atiende esa petición (MediatR) y la regla de la entidad a la que llama. El código se lee del original cada vez; no se copia en tu repositorio. En el Studio puedes pedir ayuda a la IA para una tarea: ves el texto exacto antes de enviarlo, y lo que escriba solo se guarda si lo aceptas.

**Comparar**: con los dos arrancados, Stratum les hace las mismas consultas y dice qué datos son distintos. Al original **solo se le hacen lecturas (GET)**. Para partir de lo mismo, `load` lleva a la copia, por su API, las filas que dan las listas del original; solo a una copia que esté en tu equipo.

- Si el original pide siempre algo en la dirección: `--query "api-version=1.0"`. Para rutas con un dato: `--value name=Camiseta`.
- Si piden iniciar sesión, pon la cabecera Authorization entera en `STRATUM_ORIGINAL_AUTHORIZATION` y `STRATUM_COPY_AUTHORIZATION`. No se guardan.
- Un endpoint escrito a mano se compara si está en la copia con la misma ruta que en el original.
- Que respondan igual a las lecturas no dice que creen o cambien igual: eso hay que probarlo aparte.

**Lo que no hace**: webs, gRPC, event sourcing y el servicio de identidad (en Stratum, Keycloak). Tampoco pasa los datos de verdad ni hace convivir los dos sistemas: `load` es para probar la copia.

## Dejar Stratum (`stratum eject`) (1.0)

El sistema, como un proyecto .NET normal, en otra carpeta. El original no se toca: si no te convence, borras la copia.

```bash
stratum eject --output ../padel86-sin-stratum            # la copia
stratum eject --output ../padel86-sin-stratum --build    # y compila cada servicio y el AppHost
```

- **Los paquetes `StratumKit.*` pasan a ser código tuyo**: cada servicio lleva los que usa en `src/Shared` (el gateway, en
  `shared`), con su licencia MIT. Cada servicio tiene su copia para que siga siendo independiente; si prefieres una sola,
  júntalas en un paquete tuyo.
- **Los `.g.cs` son archivos normales**: `Order.g.cs` pasa a `Order.Generated.cs`, junto a tu `Order.cs`, y ya se edita.
- **Fuera** los `stratum*.json`, los pasos del CI que necesitan la herramienta y las instrucciones de Stratum en `AGENTS.md`.
- **No se copia** `.git`, ni `.deploy` (tiene contraseñas), ni las plantillas del equipo (`.stratum`).
- **No cambian** los nombres que ven tus datos: las tablas del outbox y del inbox, los topics y las cabeceras son los mismos, así
  que la copia puede sustituir al sistema con la misma base de datos.
- Al terminar dice qué textos tuyos siguen hablando de Stratum, y si algún workflow tuyo aún usa la herramienta.

Antes, el sistema tiene que estar en la versión instalada (`stratum upgrade`). No hay vuelta: la copia no se puede volver a abrir
con Stratum, pero el original sigue siendo el de siempre.

## Asistentes de IA: `stratum mcp`

Stratum es también un servidor [MCP](https://modelcontextprotocol.io): Claude, GitHub Copilot o Cursor cambian tus
servicios a través de Stratum, en lugar de escribir a mano código que luego se regenera.

```bash
stratum mcp config            # configuración lista para pegar en Claude Desktop, Claude Code, VS Code y Cursor
```

- **Herramientas**: `list_services`, `get_service`, `event_map`, `check_event_contracts`, `verify_generated`, `resolve_merge`, `get_asyncapi`, `create_service`, `add_entity`,
  `update_entity`, `remove_entity`, `import_openapi`, `set_enum`, `remove_enum`, `add_operation`, `remove_operation`, `set_features`, `set_messaging`, `set_event_publishing`, `subscribe`, `unsubscribe`,
  `sync_subscriptions`, `set_rules`, `add_replica`, `remove_replica`, `add_relation`, `update_relation`, `add_composition`, `remove_relation`, `review_migration`, `generate_apphost`, `remove_service`.
- **Plan primero**: las que cambian algo devuelven el plan (lo mismo que `--dry-run`) y solo escriben con
  `"apply": true`, que el asistente envía cuando tú apruebas el plan. Cada herramienta ejecuta el comando de la CLI
  correspondiente: el resultado es el mismo que desde la CLI o el Studio, con la misma protección de tus archivos.
- **Recursos**: el `stratum.json` de cada servicio y `asyncapi.yaml`.
- **Prompts**: `design_from_spec` (le pasas requisitos o historias de usuario y propone servicios, entidades y eventos;
  los crea cuando lo apruebas) y `review_system` (busca problemas sin cambiar nada).
- Protocolo: stdio, compatible con clientes de la revisión 2026-07-28 y anteriores (handshake `initialize`).
- Mientras lo ejecutas desde el código fuente, un cliente MCP abierto bloquea `stratum.dll` en Windows: ciérralo antes
  de recompilar.

### Asistente en el Studio (Claude o GitHub Copilot)

El botón **Asistente** de la barra superior abre un chat al lado de cualquier página del Studio: preguntas sobre tu
sistema o pides cambios, y el modelo responde mientras escribe. En los ajustes del panel (⚙) eliges quién responde:
**Claude**, con tu clave de API, o **GitHub Copilot**, con tu suscripción.

- **Usa las mismas herramientas que el MCP**, ejecutadas dentro del Studio: lee los servicios, el modelo, el mapa de
  eventos y la especificación. También tiene herramientas propias para leer archivos, buscar en el código y ver los
  errores del compilador de un archivo (los de IntelliSense).
- **Sabe dónde estás**: el servicio abierto, la página y el archivo del editor, con lo que tiene en ese momento aunque
  no esté guardado.
- **Nunca cambia nada por su cuenta**: lo que cambia el sistema (servicios, entidades, relaciones, eventos…) aparece
  como una tarjeta con el plan y un botón **Aplicar**. Solo se aplica cuando lo pulsas, y el modelo lo ve en tu
  siguiente mensaje. Los cambios que borran piden confirmación.
- **Código**: de momento propone el código con su archivo para copiarlo, y comprueba si compila cuando se lo pides.
- **La clave**: pon tu clave de API de Claude en los ajustes del panel (⚙). Se guarda cifrada en tu equipo
  (`~/.stratum`, con DPAPI en Windows) y nunca en el repositorio. También puedes usar la variable
  `ANTHROPIC_API_KEY`. En los ajustes eliges el modelo: Sonnet 5.5 por defecto, Opus 5.5, Haiku 5.5 o Fable 5.2.
- **Qué se envía**: tu mensaje, el archivo abierto y lo que lean las herramientas van a la API de Claude con tu
  clave. Cada respuesta muestra los tokens usados. `ANTHROPIC_BASE_URL` lo dirige a un proxy de tu empresa.
- **Con GitHub Copilot**: usa el SDK oficial de Copilot, que maneja la **Copilot CLI** que tengas instalada y con la
  sesión iniciada, así que no hace falta ninguna clave. Instálala con `winget install GitHub.Copilot` (o
  `npm install -g @github/copilot`) e inicia sesión con `copilot login`. Los ajustes dicen con qué cuenta está
  conectada y ofrecen los modelos de tu plan (GPT, Claude, Gemini…), con lo que gasta cada uno en peticiones premium;
  con **Auto** elige Copilot. Solo tiene las herramientas de Stratum: ninguna de la CLI (consola, editar archivos…),
  así que cambia el sistema igual que con Claude, con planes que aplicas tú. Si la CLI está en otra carpeta, indícala
  en `STRATUM_COPILOT_CLI`.

## Qué genera

```
Orders/
├── stratum.json                     ← definición del servicio (la fuente de verdad)
├── Orders.slnx
├── Directory.Build.props        ← net10.0, nullable, warnings = errores, analyzers
├── Directory.Packages.props     ← Central Package Management
├── global.json  .editorconfig  .gitignore
├── Dockerfile  .dockerignore    ← multi-stage, usuario no-root
├── .github/workflows/ci.yml
├── src/Orders.Api/              ← lo propio del servicio: endpoints, opciones
└── tests/Orders.Api.Tests/      ← tests del contrato común
```

## Paquetes `Stratum.ServiceDefaults.*`

Uno por feature, para que quien no use una no arrastre sus dependencias:

| Paquete | Qué aporta | Dependencias |
| --- | --- | --- |
| `Stratum.Ddd` | `AggregateRoot`, `DomainEvent`, `DomainException`, `ICommand`/`IQuery` y sus handlers | Ninguna |
| `Stratum.ServiceDefaults` | `AddStratumServiceDefaults()`, `UseStratumServiceDefaults()`, `MapStratumDefaultEndpoints()`, `AddValidatedOptions<T>()`, `AddStratumApplication()` | Solo ASP.NET Core + `Stratum.Ddd` |
| `Stratum.ServiceDefaults.OpenTelemetry` | `AddStratumOpenTelemetry("servicio")` | OpenTelemetry |
| `Stratum.ServiceDefaults.Resilience` | `AddStratumResilience()`, `AddStratumServiceDiscovery()` | Microsoft.Extensions.Http.Resilience, Microsoft.Extensions.ServiceDiscovery |
| `Stratum.ServiceDefaults.Authentication` | `AddStratumAuthentication()` (sección `Auth`) | JwtBearer |
| `Stratum.ServiceDefaults.Caching` | `AddStratumCaching("servicio").WithEntities<TContext>(...)`, `EntityCache` (sección `Caching`) | HybridCache, Aspire StackExchange.Redis, EF Core |

Todos comparten versión con Stratum (`<Version>` en `Directory.Build.props`). Las versiones de sus dependencias viven en `Directory.Packages.props` de este repo; un servicio generado solo fija `Stratum.*`.

**Flujo de una actualización de seguridad:** subir la dependencia aquí → nueva versión de Stratum → en cada servicio, `stratum upgrade` → PR.

| Siempre incluido | Opcional (`--no-x` / `--x`) |
| --- | --- |
| Health checks `/health/live` y `/health/ready` | `observability`: OpenTelemetry (trazas, métricas, logs) |
| Errores `application/problem+json` con `traceId` y `correlationId` | `openApi`: documento OpenAPI + Scalar en `/scalar` (solo Development) |
| `X-Correlation-ID` en respuesta y en cada log | `resilience`: retry/timeout/circuit breaker en todo `HttpClient` |
| Logs JSON en producción y legibles en desarrollo | `auth`: JWT bearer, autenticado por defecto (**off** por defecto) |
| Configuración validada al arrancar (`AddValidatedOptions<T>`) | `tests`, `docker`, `ci` |
| API versionada (`/api/v1`) y puerto local estable por servicio | `mcp`: servidor MCP en `/mcp` con las entidades (**off** por defecto) |
| `Idempotency-Key` en POST/PUT/PATCH/DELETE | `cache`: lecturas en caché (HybridCache + Redis), olvidadas al guardar (**off** por defecto) |

## Cómo funciona

```
stratum.json ──► ServiceDefinition ──► ServiceGenerator (puro, en memoria) ──► FileWriter (CLI)
                                         │                                └─► zip / repo (editor visual, futuro)
                                         └── templates/service/** (recursos incrustados)
```

- **`src/Stratum.Core`**: modelo, motor de plantillas y generador. No escribe en disco, así que el editor visual podrá reutilizarlo tal cual.
- **`src/Stratum.Cli`**: la CLI (`new`, `add entity`, `aspire`, `studio`, `upgrade`). Sin dependencias externas: solo .NET y ASP.NET Core.
- **`src/Stratum.Studio`**: el editor visual (componentes Blazor y estado), sobre `Stratum.Core`.
- **`src/Stratum.ServiceDefaults*`**: los paquetes que consumen los servicios generados, con sus tests en `tests/`.
- **`templates/service`**: plantillas como archivos reales (C#, XML, YAML, JSON), fáciles de leer y editar:
  - `{{Service}}`, `{{service-kebab}}`, `{{DevPort}}` y `{{StratumVersion}}` en el contenido; `__Service__` en las rutas.
  - Líneas con `@stratum:if feature`, `@stratum:if !feature`, `@stratum:else` y `@stratum:end` dentro de cualquier comentario. La línea de la directiva se elimina del resultado.
  - Un archivo cuya plantilla queda vacía no se genera.
  - `_gitignore` → `.gitignore` y `_github/` → `.github/`, para que no haya archivos ocultos en las plantillas.

## Desarrollo

```bash
dotnet build Stratum.slnx
dotnet test Stratum.slnx

# Mientras los paquetes no estén en nuget.org: empaqueta en local y apunta el servicio a esa carpeta.
dotnet pack Stratum.slnx -c Release -o ./artifacts/packages
dotnet run --project src/Stratum.Cli -- new Orders -o ../Orders --package-source ./artifacts/packages
```

`--package-source` genera en el servicio un `nuget.config` con *package source mapping*: `Stratum.*` sale solo de esa carpeta y todo lo demás solo de nuget.org. Si reempaquetas la misma versión, borra la caché: `dotnet nuget locals global-packages --clear` (el smoke test ya lo hace solo para `Stratum.*`).

Test de extremo a extremo (genera, compila, arranca y prueba los endpoints):

```powershell
# Windows
powershell -ExecutionPolicy Bypass -File scripts\smoke-test.ps1
powershell -ExecutionPolicy Bypass -File scripts\smoke-test.ps1 -CloseRunning   # cierra antes el Studio o el MCP que estén en marcha desde este repositorio
```

```bash
# Linux / macOS / Git Bash
./scripts/smoke-test.sh
```

Al final, si Docker está arrancado (con contenedores Linux), los dos lanzan la **prueba de punta a punta**
(`scripts/e2e-test.ps1` / `scripts/e2e-test.sh`): genera un sistema pequeño (Catalog publica `Product`, Orders en
clean-ddd guarda una réplica, Mailer es un worker que escucha `ProductCreated`, gateway delante), lo arranca de verdad
con Aspire (Postgres y Kafka en contenedores) y lo llama por el gateway: crear y leer (con `Location` apuntando al
gateway), validación, el evento procesado por Orders y por el worker, la carga inicial de la réplica, Scalar a través
del gateway, la concurrencia (412), el ciclo de vida y el historial. Después abre el **backoffice en un navegador de
verdad** (0.77, `scripts/e2e-backoffice.mjs`, con `playwright-core` y el Edge o Chrome que ya tienes): inicia sesión con
el Keycloak del sistema (`demo` / `demo`), crea un producto (los números como números), comprueba las reglas del
formulario, lo edita, mira su historial, simula a otro usuario guardando el mismo producto (412 y «Recargar»), lleva un
pedido por su ciclo de vida (solo los botones posibles) y lo borra. Si un paso falla, deja una captura en la carpeta
temporal (`stratum-e2e-backoffice`). Necesita Node.js 22+ (el backoffice ya lo pide); sin Edge, Chrome ni Chromium ese
paso se salta (`E2E_BROWSER=<ejecutable>` para usar otro). Después lo pasa a **monolito modular** y lo arranca otra vez: una sola base de datos con un esquema por
módulo, y los eventos van entre módulos dentro del proceso, sin Kafka. Por último vuelve a microservicios llevándose los
datos (`--move-data`) y comprueba que lo creado en el monolito sigue ahí. Tarda unos minutos (la primera vez, lo que tarda Docker
en bajar las imágenes). En CI corre en Ubuntu (el runner de Windows solo tiene contenedores Windows: se salta). Se
salta con `-SkipE2e` / `STRATUM_SKIP_E2E=1`, y se puede lanzar sola:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\e2e-test.ps1
```

**Reglas del backoffice** (lo que el smoke comprueba con `scripts/backoffice-request-check.ts`):

- Lo que un formulario envía pasa siempre por `toRequest` (en `core.g.ts`) con el `ServiceModel`. Ahí cada valor
  recibe el tipo JSON que espera la API, en todos los niveles: dentro de value objects, de elementos y de listas. Un
  `<input type="number">` da texto ("12.5"), y System.Text.Json no lee texto como número: la API responde 400 («could
  not be converted to ...Contract»).
- Un tipo de campo o un editor nuevo se añade a `normalize` (enviar), a `problemOf` (validar, también dentro de los
  elementos de una lista) y al modelo de prueba de `backoffice-request-check.ts`, que recorre el modelo generado y uno
  propio con todos los anidamientos y falla si algún número no llega como número.

### Publicar una versión en nuget.org

Los paquetes se llaman **`StratumKit.*`** en nuget.org (`StratumKit.Cli`, `StratumKit.ServiceDefaults`,
`StratumKit.Messaging`…): el prefijo `Stratum.` lo tiene reservado otra cuenta. Los namespaces, los ensamblados y el
comando `stratum` siguen llamándose Stratum. Los servicios de antes de la 0.36.1 usan `Stratum.*`: cualquier cambio o
`stratum upgrade` los renombra.

Los paquetes (`StratumKit.Cli` y las librerías `StratumKit.*`) se publican desde GitHub Actions al subir un tag de versión,
con *Trusted Publishing* de nuget.org: no hay ninguna API key guardada en el repositorio.

Una sola vez:

1. En nuget.org, con tu usuario: **Trusted Publishing → Create policy**, para este repositorio de GitHub y el workflow
   `release.yml`.
2. En GitHub: **Settings → Secrets and variables → Actions → New repository secret** `NUGET_USER` con tu nombre de
   usuario de nuget.org (no una clave).
3. Opcional: pide a nuget.org la reserva del prefijo `StratumKit.` (account@nuget.org) para que nadie más publique
   paquetes con ese prefijo.

En cada versión:

```bash
# <Version> de Directory.Build.props ya es la nueva (p. ej. 0.36.0)
git tag v0.36.0
git push origin v0.36.0
```

El workflow comprueba que el tag coincide con `<Version>`, pasa el smoke test, empaqueta con `-p:StratumPublished=true`,
publica en nuget.org (con símbolos) y crea la release de GitHub con los paquetes. Una versión publicada no se puede
volver a subir ni borrar (solo ocultar): si algo falla, se corrige con la siguiente.

Con Stratum en nuget.org:

```bash
dotnet tool install -g StratumKit.Cli     # o: dotnet tool update -g StratumKit.Cli
stratum upgrade --path <sistema>       # versiones al día; quita los nuget.config que solo servían para los paquetes locales
stratum aspire --path <sistema>        # lo mismo en la raíz del sistema
```

Para instalar `stratum` como herramienta global desde el código (sin publicar):

```bash
dotnet pack src/Stratum.Cli -c Release -o ./artifacts/packages
dotnet tool update -g StratumKit.Cli --add-source ./artifacts/packages
```

Empaquetada así (en local), la herramienta lleva dentro los paquetes `Stratum.*` de su versión (`dotnet pack` de la CLI empaqueta también las
librerías). Mientras no estén en nuget.org, `stratum` los copia a `~/.stratum/packages` (o a la carpeta de
`STRATUM_PACKAGES`) y los servicios los restauran de ahí: `stratum new` les genera un `nuget.config` con esa carpeta,
`stratum upgrade` (y *Actualizar paquetes*) se la añade a los que no la tienen y `stratum aspire` hace lo mismo en la raíz
del sistema, desde donde el AppHost restaura todos los servicios. Una carpeta que no cambia entre versiones, así que
actualizar la herramienta no deja a los servicios sin paquetes.

## Roadmap

1. ✅ **Fase 1**: CLI + servicio con la base común.
2. **Fase 2**
   - ✅ 2a: lo común en paquetes `Stratum.ServiceDefaults.*` + `stratum upgrade`.
   - ✅ 2b: `stratum add entity` con CRUD, EF Core (PostgreSQL o SQL Server) y tests con SQLite en memoria.
   - ✅ 2c: publicar los paquetes en nuget.org desde CI al crear un tag (Trusted Publishing).
3. ✅ `stratum aspire`: AppHost de Aspire para todos los servicios.
4. ✅ **Fase 3**: editor visual `stratum studio` (Blazor Server sobre `Stratum.Core`).
5. ✅ Entidades editables: cambiar, renombrar y eliminar propiedades y entidades sin pisar tu código (`stratum entity`, Studio).
6. ✅ Migraciones guiadas: renombrados sin perder datos, avisos de lo que borra datos, SQL y deshacer (`stratum migration review`, Studio).
7. ✅ Features editables en servicios existentes (`stratum feature`, Studio), paquetes y archivos que sobran se quitan, `.g.cs` editados a mano detectados.
8. En curso: mensajería entre servicios. ✅ `Stratum.Messaging`, outbox/inbox con EF Core, Kafka con Aspire, publicar eventos de entidades (CLI y Studio). ✅ Suscripciones y mapa de eventos. ✅ Azure Service Bus e `Idempotency-Key`.
9. En curso: ✅ AsyncAPI, ✅ servidor MCP, ✅ referencias entre entidades y operaciones del agregado, ✅ importar OpenAPI, ✅ feature `mcp` en los servicios.
10. ✅ Nombres de Stratum: paquetes `Stratum.*`, `stratum.json`, `.stratum`, con migración automática (`stratum upgrade`).
11. ✅ Enumerados (`stratum enum`, Studio, MCP, import de OpenAPI). ✅ Mapa de eventos gráfico y editable en el Studio.
12. ✅ Listas: de valores (`Tags:string[]`) y de objetos con tipos de elemento (`Items:OrderItem[]`), en CLI, Studio, MCP, eventos e import de OpenAPI. ✅ Operaciones sobre listas (`AddItem`, `RemoveItem`).
13. ✅ Buenas prácticas de dotnet/skills en las plantillas, `AGENTS.md`, `.http`, siguientes pasos con Aspire y mejoras del Studio.
14. ✅ Operaciones publicadas como eventos de integración propios (`OrderShipped`).
15. ✅ Sin dependencias de orden: la mensajería se activa al publicar o escuchar; el Studio recarga los cambios externos.
16. ✅ Carpetas para los servicios dentro del sistema; abrir en Visual Studio / VS Code / Rider; compilar y probar desde el Studio.
17. ✅ Diseñador de eventos en una ventana aparte: lienzo con paleta de servicios, conectar y desconectar arrastrando, publicar eventos sueltos.
18. ✅ Ventanas flotantes en Entidades para propiedades, operaciones, enumerados y tipos de elemento.
19. ✅ Especificación e historias de usuario (`stratum spec`) que se mantienen al día con el modelo.
20. ✅ Studio en español e inglés.
21. ✅ Relaciones 1–N y 1–1 con qué pasa al borrar, filtros por referencia y composición (`stratum relation`, diseñador de entidades). Siguiente: relaciones N–M.
22. ✅ Trazas de eventos en el Studio: del outbox al broker y a cada servicio que escucha, con lo que no ha llegado, errores y enlaces a Aspire y Kafka UI.
23. ✅ Publicar en nuget.org (prefijo `StratumKit.*`, la herramienta como `StratumKit.Cli`).
24. ✅ Validaciones por propiedad (`stratum rule`): longitud, formato, patrón y rango en la API, el dominio, la columna y los tests.
25. ✅ Réplicas de entidades de otros servicios (`stratum replica`), al día con sus eventos y con carga inicial de lo que ya existía.
26. ✅ Trazas de eventos: reintentar un mensaje fallido y enviar eventos de prueba desde el Studio.
27. ✅ Avisos de cambios que rompen contratos con los servicios que escuchan; cada handler va por su cuenta ante un fallo.
28. ✅ Listados con orden (`?sort=-createdAt`) y búsqueda (`?search=ana`).
29. ✅ Relaciones N–M (`Tags:Tag[]`, `stratum relation add Customer Tag --many`).
30. ✅ Despliegue opcional con Docker Compose o Azure Container Apps (`stratum deploy`, `aspire deploy`).
31. ✅ Al eliminar un servicio, borrar también su base de datos del contenedor (`--drop-database`).
32. ✅ Gateway único (YARP) para el frontend, en modo proxy o BFF (`stratum gateway`).
33. ✅ Editar tu código desde el Studio (Tu código), sin salir del navegador.
34. ✅ Proveedor de identidad local (Keycloak) para el BFF y los servicios con Autenticación; Código del sistema en el Studio.
35. ✅ Prueba de punta a punta: un sistema arrancado de verdad y llamado por su gateway, en el smoke test y en CI.
36. ✅ Migración Initial automática al aplicar las primeras entidades (Studio), y aviso de servicios sin migraciones.
37. ✅ Bases de datos del sistema (`stratum database`, Studio): ver cuáles usa cada servicio y borrar las que ya no usa ninguno.
38. ✅ Ejecutar sistema crea la migración Initial que falte y detecta las bases de datos creadas sin migraciones; migraciones con el sistema arrancado (aviso y errores explicados).
39. ✅ Workers (servicios sin API que reaccionan) y tareas programadas (`stratum job`).
40. ✅ Monolito modular (`stratum monolith`): los servicios del sistema como módulos de un solo proceso, eventos dentro del proceso.
41. ✅ Un esquema por servicio; en el monolito modular, una sola base de datos con un esquema por módulo.
42. ✅ Llevar los datos al cambiar entre monolito y microservicios (`--move-data`).
43. ✅ Extraer un módulo del monolito a su propio microservicio (`stratum monolith extract`; el resto sigue dentro; eventos por el broker).
44. ⏳ Un usuario de base de datos por módulo, con permisos solo sobre su esquema.
45. ✅ Los servicios que escuchan siguen los cambios del publicador (contrato, réplica, renombrados) y la réplica se recarga sola si cambian sus datos.
46. ⏳ Ventana de compatibilidad para cambios que rompen contratos (el evento lleva el dato viejo y el nuevo durante una versión).
47. ✅ El sistema en GitHub (`stratum github`): publicar (un repositorio para todo el sistema o uno por servicio), estado con CI y pull requests, subir cambios con pull request, bajar cambios, clonar.
48. ⏳ GitHub, fase 2: versiones por servicio con su release e imagen Docker en GitHub Packages; mantenimiento (`stratum upgrade` en todos con un pull request por servicio, Dependabot).
49. ✅ Aviso de versiones nuevas de Stratum en nuget.org y actualización con un botón en el Studio (`stratum update`).
50. ✅ Ver los datos de las bases de datos del sistema desde el Studio (Bases de datos → Ver datos: tablas y primeras filas, solo lectura).
51. ✅ Editor de código en el Studio (Monaco, el de VS Code): colores, buscar, errores de compilación en sus líneas y plantillas de Stratum.
52. ✅ Caché de lecturas (`stratum cache`): HybridCache con Redis, Valkey o Garnet en Aspire, olvidada sola al guardar las entidades.
53. ✅ IntelliSense en el editor del Studio (Roslyn: sugerencias de tipos y miembros, documentación, parámetros y errores mientras escribes).
54. ⏳ Caché, fases 2 y 3: tareas programadas en una sola instancia (bloqueo en Redis), sesión del gateway BFF compartida y caché de salida en el gateway.
55. ✅ Asistente en el Studio, fase A: chat lateral con Claude, las herramientas del MCP y las del Studio, contexto de la página y planes que aplicas tú.
56. ⏳ Asistente, fases B y C: editar código con diff y comprobación de Roslyn, «Explicar este error», modelos locales (Ollama), historial por sistema.
57. ✅ Explorador de archivos en Tu código, como el de Visual Studio: árbol de proyectos, pestañas, menús contextuales, plantillas, errores por archivo y protecciones.
58. ⏳ Explorador, fase B: arrastrar y soltar (con el namespace), renombrar una clase con Roslyn en todo el código, Ctrl+P para abrir por nombre.
59. ✅ GitHub Copilot en el asistente del Studio (Copilot SDK con la Copilot CLI de la persona), con las mismas herramientas y planes que Claude.
60. ✅ GitHub, lo que ya existe: detectar el repositorio de la carpeta y trabajar con él sin crear nada, los repositorios de la cuenta (usar uno vacío, traer uno a otra carpeta) y crear solo lo que falta.
61. ✅ Escenarios, fase A: flujos de negocio de punta a punta (`scenarios/*.scenario.json`) ejecutados contra el sistema arrancado, desde la CLI (con informe JUnit), el Studio (editor con esquema y progreso en vivo, «Guardar como escenario» desde las trazas) y el MCP.
62. ⏳ Escenarios, fase B: en CI (arrancar el sistema en el workflow), contra un entorno compartido y de resiliencia (parar un servicio y comprobar que el evento llega al volver).
63. ✅ Value objects: `stratum valueobject` (records iguales por valor y válidos desde su constructor, con un archivo tuyo para su comportamiento), guardados como *complex types* de EF Core 10 (columnas de la entidad, opcionales, listas en JSON) y los de un solo campo como una columna con conversión; en el Studio y en MCP.
64. ✅ Backoffice, fase A: `stratum backoffice`, React + TypeScript + Vite generado de los servicios y servido por el gateway (listados, detalle con lo relacionado, formularios con las reglas de la API, operaciones), cliente tipado de la API, ajustes por entidad y `src/custom` para lo tuyo.
65. ⏳ Backoffice, fase B: tests de pantalla generados (activarlo y ajustar cada entidad desde el Studio ya está, 0.69). Fase C: exportar a CSV y acciones en lote (el historial de cambios ya está, 0.76).
66. ✅ Contratos de eventos: un cambio que rompe un evento que escucha otro servicio se avisa primero, con los archivos del consumidor que lo usan (CLI, Studio mientras editas y al aplicar con confirmación, diseñador, MCP), y `stratum events check` revisa el sistema entero (código 1 para CI).
67. ✅ El código en una ventana aparte (como las trazas): el explorador y el editor a todo el tamaño de la ventana, con cualquier carpeta del sistema.
68. ✅ Value objects dentro de los tipos de elemento (`OrderLine.UnitPrice:Money`): en la base de datos como columna (JSON o su valor), en la API, los eventos, AsyncAPI, el backoffice (una tarjeta por elemento) y el Studio.
69. ✅ Equipos, fase 1: `stratum merge` resuelve las fusiones de git (modelos por significado, código generado, AppHost, snapshot de EF), también desde el Studio y el MCP. Fase 2 ✅ (0.72): `stratum verify` y comprobaciones en los pull requests (verify y `stratum events check` en el CI generado, lo generado plegado con `.gitattributes`). Fase 3 ✅ (0.75): responsables por servicio (`stratum owners`, CODEOWNERS) y el plan del cambio comentado en cada PR (`stratum diff`).
70. ✅ Concurrencia optimista (0.73): versión de fila por entidad (xmin / rowversion), ETag e If-Match en la API (412), y el backoffice la envía y ofrece recargar.
71. ✅ Ciclo de vida del agregado (0.74): estados y transiciones por operación (`stratum entity lifecycle`), con su comprobación en el dominio (422), el diagrama en el Studio y la especificación, y en el backoffice solo las operaciones posibles en el estado actual. Después: el backoffice en la prueba e2e con navegador; sagas; auditoría.
72. ✅ Equipos, fase 3 (0.75): responsables de cada servicio y del sistema en `.github/CODEOWNERS` (`stratum owners`, Studio, MCP) y el plan del cambio de cada pull request (`stratum diff`: qué cambia en los modelos, qué rompe la API o los eventos, la base de datos sin migración y quién revisa), comentado por el CI.
73. ✅ Historial de cambios (0.76): `stratum entity audit` guarda quién, cuándo y cada campo antes y después de cada cambio (tabla audit_entries, en la misma transacción), `GET .../{id}/history` y la pestaña Historial del backoffice; Studio y MCP.
74. ✅ El backoffice en la prueba de punta a punta (0.77): un navegador de verdad contra el sistema arrancado (Keycloak, BFF, crear, reglas, editar, historial, 412, ciclo de vida y borrar), con capturas si falla.
75. ✅ Despliegue en un servidor propio (0.78): `stratum deploy add docker --public-url` lleva el sistema entero a un VPS con Docker: Caddy con HTTPS (Let's Encrypt) como única puerta, Keycloak en `/auth` con el realm y contraseñas del servidor, el backoffice compilado en la imagen del gateway y el resto de puertos cerrados; Studio y MCP.
76. ✅ Monitorización en el servidor (0.79): `stratum deploy monitoring on` añade Grafana en `/grafana` con Prometheus, Loki y Tempo: métricas, logs y trazas de todos los servicios guardados 15 días, un panel del sistema y la telemetría también en el dashboard de Aspire.
77. ✅ Referencias a réplicas (0.80): `CustomerId:Customer` o `OrderLine.ProductId:Product` cuando Customer y Product son réplicas de otros servicios: la API comprueba que el id está en la réplica (400 / 422), sin clave ajena, y el backoffice los elige de la lista del servicio dueño.
78. ✅ Tests generados que conviven con tus reglas (0.81): `AdjustSample` (cada petición de los tests de una entidad pasa por él) y `ApiFactory.SeedTestData`, los dos tuyos y opcionales; las filas de `TestReplicas` con valores de ejemplo. Y dos arreglos del caso práctico: el evento de una operación sigue su nombre (vacío en el Studio, sin `Expireded`) y `unsubscribe` quita el evento de una operación aunque haya réplica de esa entidad.
79. ✅ Sesión del gateway en el servidor (0.81.1): la cookie solo lleva la clave, con el nombre del sistema, y los inicios de sesión a medias no se acumulan. Arregla el 431 del proveedor de identidad con varios sistemas en `localhost`.
80. ✅ Compatibilidad entre versiones (0.82): `stratum events check --against` (los mensajes que aún están en el broker y los servicios de la versión desplegada) y `stratum migration check --against` (la versión desplegada sobre la base de datos migrada: volver atrás), en el CI de cada pull request. Siguiente: el test de vuelta atrás en CI (la versión anterior arrancada sobre la base de datos migrada) y la ventana de compatibilidad (46).
81. ✅ Hooks de git (0.83): tras un merge, pull o rebase, lo generado que no casa con el modelo se regenera; un push que el CI rechazaría se para (`stratum github hooks`; los añade `publish` y los activa `clone`).
82. ✅ Studio más ordenado (0.84): menú con buscador (Ctrl K), grupos plegables, el servicio en su bloque y modo solo iconos; Ejecutar con barra de estado fija y pestañas; Servicios en pestañas; el mapa de eventos con filtros y una tabla de 10 filas con scroll.
83. ✅ Historias, desarrollo guiado por la especificación (0.85): historia → plan de modelo (`## Modelo`, sin IA) → tareas (tu código, que se marcan solas) → verificación (un test por escenario con `[Trait("Escenario", …)]`, `stratum story check --run`). En la CLI (`stratum story`), el MCP y el Studio (**Historias**).
84. ✅ Cambios, spec-driven como OpenSpec (0.86): `docs/cambios/<ID>/` con propuesta, requisitos (escenarios por requisito), diseño (comandos del modelo por servicio, también para crear uno) y tareas (las del plan se añaden solas); coherencia sin IA, verificación con los tests y archivo en la spec viva (`docs/specs`). En la CLI (`stratum change`), el MCP (`spec_change_*`) y el Studio (**Cambios**, con pestañas, editor grande y ventana propia).
85. ✅ Cambios más guiados (0.87): un servicio creado por un cambio entra solo en el AppHost; la coherencia avisa de comandos de servicio bajo `### sistema` y de títulos con espacios; el plan dice qué fallaría; Archivar dice qué falta; el diseñador de eventos dibuja las réplicas.
86. ✅ Plan fiable (0.88): simulado en orden sobre una copia del sistema, bloques de un servicio repetidos en su sitio, aplicar dos veces no cambia nada y `subscribe`/`replica add` buscan el otro servicio desde el sistema.
87. ✅ Diseño sin comandos (0.89): la pestaña Diseño como lista por servicio, en palabras, y formularios en un panel lateral para servicios, entidades, datos, listas de valores, valores compuestos, acciones con sus estados, reglas, avisos, escuchas y réplicas.
88. ✅ Modo cambio (0.90): el Studio y el diseñador de eventos trabajan sobre el modelo del cambio; guardar deja el modelo del servicio en el cambio (`stratum model apply --from`) y el sistema no cambia hasta aplicarlo.
89. ✅ La IA propone el diseño desde los requisitos (0.91): asistente del Studio o Claude Code con tu cuenta (prompt `propose_design`), comprobado sobre una copia (`spec_change_design`, `stratum change propose`) y añadido solo si todo funciona.
90. ✅ Diseño que se puede corregir (0.92): editar cada paso, un paso de estados por entidad, avisos antes de aplicar y formularios en orden; modo cambio con servicios nuevos; editor de código que se recupera solo y deja copiar los errores.
91. ✅ Nada en marcha al cerrar, y el Studio probado con clics (0.93): cerrar el Studio cierra lo que abrió, aviso de lo que quedó de otra sesión, `stratum ps` y `stratum stop`; el smoke test dice qué proceso bloquea la compilación (`-CloseRunning` lo cierra) y usa el Studio en un navegador de verdad, también en el CI.
92. ✅ Requisitos con formulario y «qué hago ahora» (0.94): los formularios escriben `requisitos.md` siempre bien formado y arreglan el que no lo está; cada cambio dice su siguiente paso (también `stratum change show`); las tareas y los tests se abren en el editor de Stratum.
93. ✅ Handlers y tests guiados (0.95): un formulario escribe el handler con su consulta del repositorio (`stratum handler`) y el test de un escenario a partir de lo que dice (`stratum change test`); el asistente propone archivos de código, comprobados antes de enseñarlos y guardados solo si los aceptas.
94. ✅ Deshacer un cambio aplicado (0.96): `stratum change undo` y **Deshacer el cambio…** en el Studio: el sistema como estaba, con una copia de tu código si hace falta quitarlo.
95. ✅ Tests de la API y datos únicos (0.97): **Crear test** rellena los escenarios que crean, modifican o piden una acción; una regla hace único un dato (índice, 422 y tests); y el formulario del Diseño ofrece como tipo las copias de otros servicios.
96. ✅ Despliegue desde GitHub a tu servidor Linux (0.98): opcional; pasa los tests, envía el código por SSH, comprueba que funciona y, si no, vuelve a la versión anterior; con su pantalla **Despliegue** y `stratum deploy github`.
97. ✅ Lo que rompe un cambio, al momento (0.98.1): aplicar compila lo que toca y a quien escucha sus eventos, con los errores en palabras y los `null` que faltan a un clic; el plan avisa antes; `TestEvents` para que los tests no se rompan; `global.json` del sistema y `stratum clean`.
98. ✅ Reglas de arquitectura y un solo veredicto (0.99): `stratum rules` (un cambio que rompe una no se aplica; las leen los asistentes) y `stratum check` (generado, reglas, contratos, requisitos y tests), también en el Studio (**Comprobar**), el CI y los pull requests.
99. ✅ Primera versión para quien no lo conoce (1.0): `stratum eject` (irse sin ataduras), README en inglés, un [ejemplo](../examples/shop/README.md) que se hace con un script y que la prueba de humo repite en cada cambio, el porqué de la regla en `stratum check`, y los handlers escritos con el formulario, en inglés como el resto de lo generado.
100. ✅ MongoDB como base de datos por servicio (1.1), con lo que respondió la prueba previa (`docs/pruebas/mongodb`: 12 de 14, y los dos NO eran el mismo error con otro nombre) y una prueba contra un MongoDB de verdad. ⏳ Con MongoDB: desplegarlo (contraseña), «Ver datos» y el monolito. El resto de ideas, en [docs/ideas.md](ideas.md).
101. ✅ Lo que enseñó llevar un sistema de verdad hasta su servidor (1.2): los paquetes del backoffice se comprueban y se reparan antes de arrancar (`stratum backoffice repair`), cada test que falla dice su propio motivo y de qué servicio es, las reglas de los campos de un value object en su diálogo, el inicio de sesión se activa sin romper los tests con un `ApiFactory.cs` tuyo, y los repositorios en `master` tienen su CI y su despliegue.
102. ✅ Menos tropiezos y copias de seguridad (1.3): copias de seguridad en el servidor, probadas restaurándolas, antes de cada despliegue y también fuera de él (`stratum deploy backups`); qué tiene que cumplir lo que se elige de otro servicio (`--requires "Status = Active"`), sin código; cambiar en el Diseño los datos de una copia; un mapa de eventos que no alarma si lo que viaja es igual; y el editor de código restaura solo los paquetes que faltan.
103. ✅ Leer un sistema .NET que ya existe (1.4): `stratum adopt` y **Sistema existente** en el Studio: servicios, API, datos, eventos y llamadas con archivo y línea, lo que no cuadra, lo que no se entiende y cuánto podría generar Stratum, sin tocar ese sistema y sin IA (opcional para lo no entendido). Medido con cinco sistemas públicos y con uno de Stratum, cuyo modelo se conoce.
104. ✅ Copiar a Stratum un servicio que ya existe (1.5): `stratum adopt copy` y **Sistema existente › Copiar**: el plan antes de crear nada, el servicio, las tareas con su código original para lo que va a mano, y la comparación de lo que responden el original y la copia. Probado con los servicios de seis sistemas públicos. Un dato puede llamarse `From`. ⏳ Siguiente: pasar los datos y que los dos convivan mientras se cambia.
105. ✅ Procesos entre servicios (1.6): `stratum process` y **Procesos** en el Studio: qué espera cada paso, cuánto tiempo y qué se deshace si no llega; guardados con la entidad, vigilados por el propio servicio, y a la vista los que están en marcha y los atascados. Los servicios se identifican entre ellos con el Keycloak del sistema (cada uno con su cliente), y las copias traen lo que ya existía aunque el otro pida iniciar sesión.
106. ✅ Permisos (1.7): `stratum access` y **Permisos** en el Studio: roles por acción, quién solo con lo suyo y qué se ve sin iniciar sesión, comprobado en el servicio y con sus tests; el backoffice, solo para sus roles; los roles, en el Keycloak local y en el del servidor. El gateway deja pasar las cookies del frontend, y el backoffice desplegado se sirve también cuando hay una web.
107. ✅ Una web pública (1.8): `stratum web` y **Web** en el Studio: `<Sistema>.Web`, diseñada con Lienzo sobre las entidades, las reglas y los permisos de tus servicios, al día con ellos, servida por el gateway y desplegada con lo demás. Y el registro de clientes (`stratum identity registration`): con un rol que solo ve lo suyo, el correo confirmado y, en el servidor, cerrado hasta que se pueda enviar correo.
108. ✅ Las páginas de la web, propuestas (1.9): `stratum web pages` y un asistente en **Web**. Stratum saca de los permisos qué páginas hacen falta y quién ve cada una, propone los nombres en español y Lienzo 0.3 las hace, enlazadas en el menú. Y una lista con lo que le falta a cada página y el siguiente paso.
4. **Fase 4**: varios servicios conectados (eventos, Aspire AppHost, docker-compose).
