# Cómo usar Korat MCP Hub

[English](getting-started-user.en.md) · [Русский](getting-started-user.ru.md)

## Inicia sesión y elige el idioma

Abre `<cloud-url>/app/signin` con la dirección HTTPS que te dio el operador.
Los métodos de inicio de sesión dependen de la instalación. Puedes crear una
cuenta sin invitación. Para ver las fichas que han compartido contigo, usa el
inicio de sesión único (SSO) de tu organización y acepta la invitación del equipo.

Abre el menú con el icono del globo en la pantalla de inicio de sesión o
en la barra superior de la consola, en la computadora o en el teléfono.
Elige **English**, **Русский**, **Español** o **Usar el idioma del navegador**.
La elección manual se guarda en este navegador. Al cambiar el idioma,
se conservan tu cuenta, la página abierta y tus permisos. El modo
automático reconoce las variantes regionales. Si ninguno de los idiomas
del navegador es compatible, la interfaz se muestra en inglés.

## Encuentra el servicio que buscas

1. Abre **Catálogo**. Busca por nombre del servicio o del Espacio y selecciona
   un resultado para ver sus detalles. Si hay nombres repetidos, comprueba
   el nombre del Espacio y la sección en la que aparece el resultado.
2. En **Tus servicios**, el estado **Conexión al Espacio** indica que puedes
   ver las instrucciones para conectar tu Espacio. Si un servicio local
   muestra **Publicador sin conexión**, restablece la conexión del nodo
   publicador antes de usar el servicio.
3. En **Compartidos contigo**, abre un resultado con la etiqueta **Ficha del servicio**.
   La etiqueta sigue visible después de confirmar la solicitud. La ficha por sí
   sola no da acceso a las herramientas. Los permisos dependen de tu cuenta y de
   la aplicación. Solo el propietario puede conectar un cliente al Espacio
   completo. Tu organización puede permitir solicitudes para un solo servicio.
   Si aparece **Continuar con SSO**, elige esa opción y luego selecciona
   **Actualizar catálogo**. Si la búsqueda no da resultados, prueba con otro
   nombre de servicio o de Espacio.

Comprueba la organización, el Espacio y el campo **Aprobación de la publicación**.
La fecha indica cuándo se aprobó la publicación del servicio en el catálogo.
En tu solicitud puedes consultar la decisión para tu aplicación.
El Hub verifica la publicación cada vez que
abres la ficha. Si la retiraron, selecciona
**Volver a los resultados actualizados**. Un servicio con el mismo nombre
en tu propio Espacio es una entrada distinta. Si no ves **Compartidos contigo**,
borra la búsqueda. Si la ficha sigue sin aparecer, pregunta al propietario
si la ha compartido con tu cuenta.

Si no se puede verificar la ficha, el Hub oculta la lista anterior. Elige
**Volver a intentar** para comprobar la misma ficha o **Volver a los resultados actualizados**
para cargar la lista de nuevo. Si tienes que confirmar tu cuenta, elige
**Continuar con SSO**.

## Solicita acceso a un servicio al propietario del Espacio

Abre **Cómo solicitar acceso** en la ficha compartida para ver la dirección
del equipo. La URL de **Tus servicios** conecta tu propio Espacio.
Para Codex, abre **Codex CLI (perfil de trabajo)**.

- **Primera conexión.** Si ves **Copiar los ajustes de trabajo** y usas
  Codex CLI 0.144.5, pega el bloque completo en un archivo `config.toml`
  vacío en un directorio de trabajo independiente (`CODEX_HOME`). El puerto
  se aplica a toda la configuración. En un terminal que use ese directorio,
  ejecuta `codex mcp login work_catalog`.
- **Si ya tienes un perfil o no aparece el botón**, usa el perfil de TI.
  Ejecuta `codex mcp login <name>` con el nombre original de la conexión.
- **Tras la aprobación**, vuelve a la misma conexión y repite el comando.
  Si ves **Copiar los ajustes para comparar**, comprueba la dirección,
  el ID público del cliente y el puerto. Conserva la configuración actual.
  Confirma la solicitud original en la aplicación.

Deja intacto tu perfil personal. Si hay diferencias, el puerto está ocupado
o necesitas un perfil de trabajo, consulta con TI antes de continuar.

Si tu organización ha habilitado la prueba, empieza en la aplicación
registrada e inicia sesión con tu cuenta de trabajo. Comprueba la aplicación,
el propietario del Espacio, la organización, la versión del servicio y los
permisos solicitados. Si dos fichas tienen el mismo nombre, compara el
**Código de publicación** de cada una. Elige una ficha y selecciona
**Solicitar acceso al servicio**. Si solo puedes guardar el consentimiento,
el propietario no recibirá ninguna solicitud. Antes de volver a intentarlo,
pide al administrador que compruebe el registro de la aplicación.

Al abrir la solicitud, busca **Referencia de la publicación**. Si el código
del formulario tiene ocho caracteres, corresponde al inicio de esa referencia.
Si varias publicaciones empiezan igual, el formulario muestra el código
completo sin guiones. Comprueba también el Espacio y la versión del servicio
antes de decidir.

- Como empleado, sigue el enlace del comprobante a **Catálogo → Tus
  solicitudes de acceso a servicios**. Si se agota el tiempo de espera en la
  aplicación, consulta el estado antes de volver a intentarlo. Selecciona
  **Actualizar solicitudes** para ver la última decisión. Puedes elegir
  **Retirar solicitud** si está pendiente o aprobada, incluso si no tienes
  un Espacio personal.
- Como propietario, abre **Acceso → Permisos → Solicitudes de acceso a
  servicios**. Comprueba el empleado, la aplicación, el servicio y la fecha
  límite. Si aparece un número de URL de retorno, compáralo con el que ve
  el empleado. Elige **Aprobar** o **Rechazar** y confirma la decisión.

Si vuelves a iniciar la conexión desde la misma aplicación con los mismos
permisos y la misma URL de retorno, consulta **Tus solicitudes activas**.
Cada solicitud conserva su fecha límite en UTC. La fecha de aprobación de
la publicación indica cuándo se revisó el servicio. Consulta el estado de la
solicitud para saber si el propietario ya respondió. Solo puedes enviar una
nueva solicitud para una publicación sin solicitud activa. **Cancelar este
intento** mantiene las solicitudes anteriores. Para retirar una de ellas,
ve al catálogo.

Tras retirar una solicitud, selecciona **Actualizar solicitudes** y abre
la solicitud original. En **Comprobación tras la retirada**, el empleado
y el propietario pueden ver si se concedió acceso y si Hub terminó de
comprobar la actividad anterior. Si faltan datos o el campo no aparece,
la finalización queda sin confirmar. El resultado solo se aplica a esa
solicitud. La aplicación puede conservar las respuestas que ya recibió.

El piloto de conexión para empleados está desactivado de forma predeterminada.
Se aplica a un único servicio revisado y a una única aplicación en una
instalación separada. Tras la aprobación de una solicitud del piloto, tanto
el empleado como el propietario ven un aviso para que el empleado vuelva
a la aplicación.

1. Abre el servicio aprobado en el catálogo y elige **Ver solicitud**.
   En los detalles, busca la **Referencia de la solicitud** completa y la
   **Fecha límite** en UTC. Una publicación puede tener varias solicitudes.
2. Vuelve a iniciar la conexión desde la misma aplicación. En **Tus
   solicitudes activas**, compara la referencia completa y la fecha límite.
   Comprueba los permisos y el número de la URL de retorno, si aparece.
   Elige **Conectar** solo si los datos coinciden.
3. Si no puedes confirmar la solicitud o la referencia es distinta, detente.
   Pide al administrador que compruebe el registro de la aplicación, la URL
   de retorno exacta con el puerto y la ruta, la dirección del servicio y los
   permisos. Conserva la conexión que funciona. No reenvíes el enlace de acceso.

Si el estado cambia con la ficha abierta, elige **Ver solicitudes de este
servicio** cuando aparezca la opción. Comprueba la referencia y la fecha
límite de tu solicitud. Si solo ves un aviso, actualiza primero la lista.

Ambas cuentas ven que se registró la confirmación.
Otra solicitud con permisos distintos para la misma aplicación y servicio
no sustituye automáticamente a la que ya se confirmó.
En la aplicación, busca la herramienta prevista, realiza una consulta de
solo lectura autorizada y comprueba el resultado. Si funciona, no hace falta
otra solicitud. Si se cortó la conexión, vuelve a conectarte con los mismos
ajustes. Solo si la aplicación no puede volver a conectarse, por ejemplo porque
no recibió la confirmación o llevaba mucho tiempo sin usarse, retira esa
solicitud y envía una nueva desde la aplicación. El propietario del Espacio
deberá aprobarla.

La solicitud y su aprobación esperan 24 horas desde el envío. Confirma el
acceso en la aplicación dentro de ese plazo. El acceso confirmado no tiene fecha
de fin. Dura hasta que lo revoquéis tú o el propietario, o hasta que cambie el
servicio, tu participación en el equipo o el registro de la aplicación. Si se
reinicia el servidor con el mismo registro, se conservan la solicitud y el
acceso. Si cambia el registro, envía una nueva solicitud desde la aplicación.

La conexión de la aplicación dura menos que el acceso. El formulario indica
su duración antes de enviar la solicitud. El propietario ve lo mismo en la
solicitud, en **Conexión de la aplicación**.

- Sin renovación, la conexión dura aproximadamente una hora.
- Con renovación, no hace falta iniciar sesión cada hora. Tras unas dos
  semanas sin uso, la conexión termina. Mantén abierta una sola ventana de
  Codex por perfil de trabajo. Una segunda ventana con el mismo perfil puede
  cortar la conexión en ambas.

## Comparte una ficha después de la revisión

Si el acceso del equipo está habilitado, abre **Cuenta → Acceso del equipo**.
El propietario del Espacio con permisos de administrador de la organización
invita a sus colegas por ID de cuenta. Cada persona acepta la invitación
desde su propia cuenta.

1. En **Servicios**, selecciona **Asignar roles** y elige un servicio apto.
   Elige una cuenta distinta para cada rol, **Publicador**, **Revisor** y
   **Destinatario**. El propietario puede actuar como publicador.
2. El publicador selecciona **Enviar a revisión**. El revisor asignado
   comprueba el Espacio, la versión del servicio y las personas asignadas.
   Luego selecciona **Aprobar** o **Rechazar**. La aprobación agrega el resumen
   al catálogo del destinatario.
3. El propietario, un publicador autorizado o el revisor que aprobó la ficha
   puede seleccionar **Retirar**. Esto cierra la asignación de roles y quita
   la ficha del catálogo del destinatario. Para ver el cambio, el destinatario
   puede seleccionar **Actualizar catálogo**.

Si sales de **Servicios** antes de recibir la respuesta, vuelve en la misma
pestaña y espera a que se actualice la lista. Si el resultado sigue sin
confirmarse, comprueba la versión del servicio y los participantes antes
de elegir **Reintentar acción**. **Descartar reintento** cierra el aviso y
actualiza la lista. La decisión guardada sigue vigente.

## Conecta un cliente a tu Espacio

1. En **Servidores MCP**, copia la URL de **Conecta un cliente MCP a este
   Espacio**. Para una conexión personal, usa la dirección de tu Hub terminada
   en `/mcp`, por ejemplo `https://hub.korat.ai/mcp`.

   ```text
   https://<cloud-host>/mcp
   ```

   Añádela a Codex u otro cliente como servidor remoto **Streamable HTTP** con
   OAuth. Para ver un ejemplo de TOML, abre **Instrucciones para Codex y otros
   clientes**. Los clientes que solo admiten stdio no pueden conectarse
   directamente.
2. Inicia OAuth en el cliente. En el navegador, elige un solo Espacio. En
   **Autorizar acceso**, comprueba la aplicación y el Espacio antes de elegir
   **Permitir** o **Denegar**. Para usar otro Espacio, añade una entrada con
   otro nombre en la configuración de MCP y autorízala por separado.
3. Cada servidor requiere una autorización aparte. Si el Espacio está vacío,
   añade primero un servidor. En el cliente, usa `request-access__<server>`
   cuando esté disponible. Cuando el propietario lo apruebe, usa una
   herramienta conocida de solo lectura y comprueba el resultado.

Para conectar con un Espacio concreto, marca **Usar una URL específica de este
Espacio** en las instrucciones y copia la URL generada con el formato
`https://<cloud-host>/mcp/<space>`. Como propietario, también encontrarás esa
URL en **Instrucciones para conectar el Espacio** en las entradas compatibles
de **Tus servicios**. Las conexiones existentes pueden conservar sus URL.

## Revisa y revoca el acceso

- En **Resumen → Solicitudes de acceso pendientes**, abre la solicitud.
  Comprueba el cliente y el servidor, y selecciona **Permitir acceso** o
  **Rechazar**. Si el resumen muestra **Comparar comandos**, compara
  los comandos anterior y actual y sus argumentos en el detalle de la
  solicitud. Comprueba el nuevo programa en el equipo publicador antes de
  volver a aprobar el acceso.
- En **Acceso → Permisos**, selecciona **Revocar** para el cliente y el servidor
  correspondientes. Esto bloquea las sesiones nuevas y cierra las que usan
  ese permiso.
- En **Acceso → Aplicaciones conectadas**, selecciona **Revocar** y confirma con
  **Revocar acceso** para quitar el acceso OAuth de la aplicación a ese
  Espacio y cerrar sus sesiones. Para quitar una ficha del catálogo, usa
  **Retirar** en **Acceso del equipo → Servicios**.

## Administra tu cuenta

Abre **Cuenta** desde el icono de perfil de la barra superior. En **Perfil**
puedes actualizar tu nombre visible y revisar los proveedores de inicio de
sesión vinculados.

- En **Seguridad**, selecciona **Cerrar sesión** junto a la sesión de otro
  navegador y confirma con **Cerrar sesión**. Para confirmar un cambio de
  correo, abre el enlace de verificación que se envía a la nueva dirección.
- En **Tokens de CLI**, selecciona **Revocar** y confirma con **Revocar token**.
  Esta acción solo revoca el token emitido por el Hub que elegiste en la lista.

## Configura un publicador local

Ejecuta estos comandos en el equipo que publicará el servidor MCP local.
Para una conexión personal, añade la dirección del Hub terminada en `/mcp` al
cliente MCP remoto y elige un Espacio al iniciar sesión.

Sustituye `<cloud-url>` por la dirección HTTPS del Hub. Reemplaza
`<server launch command>` por el comando que inicia tu servidor MCP
sin quitar las comillas exteriores.

```bash
korat login --cloud <cloud-url>
```

La CLI abre una página para autorizarla: en el propio Hub o en tu proveedor de
identidad, si el Hub usa uno.

- **Autorización en el Hub.** `korat logout` elimina la credencial y la revoca.
  También puedes revocarla en **Cuenta → Tokens de CLI**. Caduca tras 90 días
  sin uso y, en cualquier caso, al cabo de un año.
- **Autorización en un proveedor.** `korat logout` solo elimina la copia local.
  El token de acceso puede seguir siendo válido hasta que caduque. Gestiona la
  sesión con tu proveedor.

```bash
korat mcp add my-server --command "<server launch command>"
korat up
```

El comando `korat up` ejecuta el publicador en la terminal. Si la CLI está
instalada, puedes usar `korat service install` para ejecutarlo en segundo
plano. Si ambos están en marcha, `korat up` atiende a las aplicaciones, y el
servicio vuelve a atenderlas cuando `korat up` termina. Consulta la
disponibilidad con estos comandos.

```bash
korat status
korat runtimes
korat mcp list --ids
```

Para ejecutar el Hub desde el código fuente, consulta [Getting started](getting-started.md).
