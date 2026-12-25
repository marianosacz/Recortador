# Recortador: diseño

Recortador de pantalla para Windows, inspirado en la Herramienta de recortes. La interfaz está en español.

## 0. Base

- C# con WinForms, `net11.0-windows`, `Nullable` e `ImplicitUsings` activados. Sin paquetes NuGet y sin archivos de diseñador.
- DPI: el proceso es PerMonitorV2 (`<ApplicationHighDpiMode>` más `ApplicationConfiguration.Initialize()`).
  Las coordenadas Win32 (cursor, `Screen.Bounds`, `SystemInformation.VirtualScreen`, límites de DWM) son píxeles físicos.
  Con un monitor a la izquierda o arriba del principal, el origen de la pantalla virtual es negativo. El código no supone un origen (0,0).
- Las medidas de diseño de este documento son px a 96 DPI. Se multiplican por `DeviceDpi / 96f`.
- Análisis de WinForms que condicionan el código: WFDEV004 (usar `FormClosing`/`FormClosed`), WFDEV005 (no usar
  `Clipboard.GetData` sin tipo) y WFO1000 (no declarar propiedades públicas en subclases de `Form` o `Control`).
- GDI+: los bitmaps se dibujan con rectángulos de origen y destino explícitos y `GraphicsUnit.Pixel`.
  `DrawImage(img, point)` y `DrawImageUnscaled` reescalan según el DPI de la imagen.

| Archivo | Contenido |
|---|---|
| `Program.cs` | `Program` (arranque, instancia única) y `MainForm` (ventana, bandeja, atajo, orquestación de la captura) |
| `CaptureOverlay.cs` | `SnipMode` y la capa de selección |
| `EditorForm.cs` | Editor de anotaciones, portapapeles y guardado |
| `Theme.cs` | Colores, fuentes, iconos y dibujo de barras y menús |
| `SelfTest.cs` | Pruebas de `--selftest` |
| `install.ps1` | Instalación y desinstalación |

La lógica pura vive en funciones `internal static`, para que `SelfTest` pueda llamarlas.

## 1. Tema visual (`Theme.cs`)

- Un solo lugar para colores, fuentes, iconos y el `Renderer` de barras y menús. Así todas las ventanas se ven iguales.
- El tema claro u oscuro se lee al arrancar y queda fijo. Si Windows cambiara de tema con la app en la bandeja,
  las ventanas nuevas mezclarían los dos.
- Iconos: fuente Segoe Fluent Icons, con Segoe MDL2 Assets de respaldo. Cada glifo se dibuja a su tamaño final, porque
  achicarlo le desenfoca los trazos. Se prueba además correrlo medio píxel y queda la posición con más píxeles plenos.
- `app.ico` va embebido con todos sus tamaños: la barra de título y la bandeja usan el dibujo hecho para 16 px.
- Una herramienta activa se pinta con fondo teñido. El botón principal va relleno con el color de acento.
  Las herramientas con color muestran debajo del icono una línea de ese color.

## 2. Arranque y ventana principal (`Program.cs`)

### Arranque

1. Inicializa la configuración de WinForms y fija el modo de color.
2. Con `--selftest` corre las pruebas y sale. Va antes del control de instancia única, así funciona con la app abierta.
3. Instancia única: un `Mutex` con nombre local. Si ya hay otra instancia y no se pasó `--tray`, se le señala un evento
   para que muestre su ventana, y el proceso nuevo termina.
4. La primera instancia crea `MainForm` y fuerza su handle para registrar el atajo. Muestra la ventana salvo con `--tray`.

La app termina con "Salir" en la bandeja o con un segundo evento con nombre, que usa `install.ps1` para cerrarla sin
dejar un icono fantasma.

### Ventana principal

Ventana chica, de tamaño fijo, con tres filas:

1. `Nuevo recorte` (botón principal, Ctrl+N) y el desplegable de retraso: sin retraso, 3, 5 o 10 segundos (Alt+T).
2. Cuatro botones de modo iguales: Rectángulo, Ventana, Pantalla (completa) y Forma libre. Elegir uno no dispara la captura.
3. Las teclas `Win` `Shift` `X` y el texto "desde cualquier programa". Si el atajo no se pudo registrar, muestra un aviso.

El modo y el retraso se guardan solo en memoria.

### Atajo, bandeja y cierre

- Atajo global Win+Shift+X con `RegisterHotKey` y `MOD_NOREPEAT`. Win+Shift+S es de Windows (el registro falla con el
  error 1409). No se usa Impr Pant porque Windows puede abrir a la vez su propia herramienta.
- Si el registro falla, además del aviso en la ventana sale un globo en la bandeja.
- Icono de bandeja: clic izquierdo empieza un recorte. Menú: Nuevo recorte, Abrir Recortador, Iniciar con Windows y Salir.
- "Iniciar con Windows" crea o borra el valor `Recortador` en la clave `Run` de HKCU, con `--tray`.
- Cerrar la ventana con la X la oculta. La primera vez por ejecución un globo avisa que sigue en la bandeja.

### Orquestación de la captura (`StartSnip`)

- Protegida contra reentrada.
- Oculta la ventana principal y el editor que la pidió. Si ocultó algo, espera 300 ms para que termine la animación de DWM.
- Aplica el retraso, captura, vuelve a mostrar el editor que la pidió y abre el editor nuevo encima.
- Si se cancela, vuelve la ventana principal solo si estaba visible.
- Si la captura falla, vuelve a mostrar lo que ocultó y avisa. Sin eso, el editor quedaría invisible.

## 3. Captura (`CaptureOverlay.cs`)

- `Snip(ref mode)` captura toda la pantalla virtual de inmediato, con `BitBlt` y `SRCCOPY | CAPTUREBLT`.
  `CAPTUREBLT` incluye las ventanas en capas, como los tooltips. El formato de 32 bits sin alfa deja la imagen opaca.
- En modo pantalla completa devuelve esa imagen sin mostrar nada. En los demás muestra la capa sobre la captura congelada.
- Devuelve un bitmap nuevo (lo libera quien llama) o `null` si se canceló. `mode` queda con el último modo elegido.

### La capa

- Una sola ventana sin bordes, siempre encima, que cubre la pantalla virtual. Se ubica con `SetWindowPos`.
- Ignora `WM_DPICHANGED` y responde `WM_GETDPISCALEDSIZE` con 0, para que Windows y WinForms no la reescalen ni la muevan.
- Si no consigue el primer plano, envía un toque de Alt antes de `SetForegroundWindow`.
- La coordenada de cliente es la de pantalla menos el origen de la pantalla virtual, y coincide 1:1 con el píxel capturado.
- Guarda dos copias de la imagen, normal y oscurecida al 40 %. Pinta la oscura y encima la normal en la zona activa.
  En cada movimiento del mouse invalida solo los rectángulos que cambiaron.
- El buffer de doble pintado se agranda al tamaño de la pantalla virtual mientras la capa está abierta. El máximo por
  defecto es menor y obligaría a reservar un buffer completo en cada pintada.
- La capa es siempre oscura. El borde de la selección es celeste, con una etiqueta `ancho × alto`.

### Barra de la capa

- Panel arriba y al centro del monitor donde está el cursor al abrir: Rectángulo, Ventana, Pantalla completa, Forma libre y Cerrar.
  Debajo se muestra el nombre del botón bajo el mouse.
- "Pantalla completa" desde esta barra devuelve la imagen entera sin cambiar el modo recordado. Si lo cambiara,
  el atajo siguiente capturaría al instante, sin capa.
- La barra se oculta mientras se arrastra, y apretar el botón sobre ella no empieza una selección.

### Modos

- Esc o clic derecho cancelan. El clic derecho actúa al soltar: si actuara al apretar, el evento de soltar le llegaría a
  la ventana de abajo y abriría su menú.
- Rectángulo: se arrastra de una esquina a la otra. Menos de 2 × 2 px se ignora.
- Ventana: la lista de rectángulos se arma una vez, antes de crear la capa, para que la capa no figure en ella.
  Se recorre con `EnumWindows`, de la ventana de más arriba a la de más abajo. Entran las visibles, no minimizadas y no
  ocultas por DWM. Quedan afuera el escritorio y las ventanas sin título, salvo las barras de tareas. Los límites salen de
  `DWMWA_EXTENDED_FRAME_BOUNDS`, con `GetWindowRect` de respaldo. Sin ventana bajo el cursor, se toma el monitor.
- Forma libre: se arrastra para dibujar el contorno. El resultado tiene el tamaño de su caja, con blanco fuera del
  contorno. El relleno es `Winding`: con `Alternate`, un lazo que se cruza deja en blanco la zona doble.

## 4. Editor (`EditorForm.cs`)

### Ventana

- Título `Recorte ancho × alto — Recortador`. Se abre centrada en el monitor del cursor, con hasta el 92 % del área de trabajo.
- La imagen entra al 100 % si puede, aunque quede menos margen. Si no, se ajusta al tamaño disponible.
- El ancho mínimo es el que pide la barra superior, así ningún botón cae en un menú de desborde.
- Barra superior: Nuevo | Lápiz, Resaltador, Borrador, Flecha, Rectángulo, Texto, Recortar | Deshacer, Rehacer.
  A la derecha, Guardar y Copiar.
- Barra inferior: tamaño de la imagen y, a la derecha, controles de zoom.

### Herramientas

- Funcionan como grupo de opciones: clic en la activa la suelta. Al abrir no hay ninguna activa.
- Lápiz, Resaltador y Texto son botones con menú de color y tamaño. Lápiz, Flecha, Rectángulo y Texto comparten color.
- Colores del lápiz: rojo (inicial), negro, azul, verde, amarillo y blanco. Grosores 2, 4 (inicial) y 8 px.
- Colores del resaltador: amarillo (inicial), verde, rosa y celeste, semitransparentes. Grosores 12, 18 (inicial) y 28 px.
- Los tres menús ofrecen además "Más colores…".
- El resaltado se dibuja como un solo `DrawLines` por trazo, para que no se oscurezca donde se superpone consigo mismo.
- Flecha y Rectángulo ignoran los trazos de menos de 3 px. La punta de la flecha se agranda en los trazos finos.
- Borrador: quita trazos enteros a menos de 8 px de pantalla del cursor, más medio grosor. En los textos, dentro de su caja.
- Recortar: se arrastra un rectángulo. La imagen nueva es la anterior con los trazos aplanados y recortada.
  El margen alrededor de la imagen también sirve para empezar desde afuera.

### Lienzo y zoom

- Un control con doble buffer dentro de un panel con scroll, centrado cuando es más chico que el panel.
- Zoom de 10 % a 800 %: Ctrl+rueda (mantiene el punto bajo el mouse), Ctrl+`+`, Ctrl+`-`, Ctrl+0 y los botones.
  Shift+rueda desplaza en horizontal.
- Interpolación `HighQualityBicubic` en todo zoom. Con `NearestNeighbor`, un zoom no entero duplica unos píxeles y otros
  no, y las letras salen desparejas. A 100 % el modo de desplazamiento de píxel es `Default`, que da la imagen exacta;
  en el resto es `Half`.
- Se dibuja la imagen completa, no solo la parte visible. Dibujar por partes cambia la fase del remuestreo y deja
  costuras de hasta 249/255 entre repintados parciales (medido).
- Durante un trazo se invalida solo la zona que cambió.

### Modelo y deshacer

- `record Stroke(Kind Kind, Color Color, float Width, PointF[] Points, string? Text = null)`, en coordenadas de imagen.
  `Kind`: `Pen`, `Highlighter`, `Arrow`, `Rect`, `Text`. En texto, `Width` es el tamaño de letra y `Points` es la caja.
- El estado es la imagen más la lista de trazos. Deshacer y rehacer son pilas de instantáneas de ese estado.
- Se guarda una instantánea antes de cada cambio: un trazo, un gesto de borrador que quitó algo o un recorte.
- Los bitmaps que quedan inalcanzables al descartar el rehacer se liberan en el momento. El resto, al cerrar.
- Al cerrar el editor se llama a `GC.Collect()`: la app queda en la bandeja y, sin eso, retiene cientos de MB de buffers
  del portapapeles.

### Texto

- Un clic con Texto activo abre una nota en ese punto, con fondo transparente.
- Un `TextBox` ubicado fuera de la vista hace de motor de entrada: foco, teclas muertas, copiar, pegar y deshacer.
  El lienzo pinta el texto con la misma función que arma el resultado, así la vista previa es idéntica. Pinta también el
  marco, el cursor y la selección.
- Enter confirma, Shift+Enter agrega una línea y Esc cancela. Un clic dentro del marco mueve el cursor. Un clic afuera
  confirma. Cambiar de herramienta o de zoom, deshacer, copiar, guardar o cerrar también confirman.
- El texto vacío se descarta. Los tamaños son 16, 24 (inicial) y 36 px de imagen.
- Fuente Segoe UI Semibold con un contorno fino, negro para colores claros y blanco para oscuros, para que se lea sobre
  cualquier fondo.
- Con la nota abierta, los atajos son del `TextBox`. La excepción son Ctrl+S, Ctrl+N y Ctrl+C sin nada seleccionado,
  que confirman la nota y actúan. Si no, se terminaba pegando la imagen sin la nota.

### Portapapeles y guardado

- Al abrirse, el editor copia la imagen. También con Copiar o Ctrl+C.
- Se publica un `DataObject` con `CF_DIB` (un BMP de 24 bits sin sus 14 bytes de cabecera de archivo) y `PNG`, ambos
  como `MemoryStream`. No se usa `SetImage`: en WinForms de .NET 11, cada copia perdía un `HBITMAP`, o sea un bitmap
  entero de memoria y un objeto GDI (medido). Windows genera los demás formatos a partir de `CF_DIB`.
- Guardar (Ctrl+S) propone la carpeta Imágenes y el nombre `Recorte fecha hora`. Formatos: PNG (por defecto), JPEG,
  GIF y BMP. El JPEG va en calidad 100, porque la calidad por defecto de GDI+ ensucia las letras.
- Cerrar con cambios sin copiar ni guardar pregunta si se quieren guardar.

### Aviso de copiado y guardado

- Una píldora oscura, centrada abajo, con una tilde que se dibuja: "Copiado" o "Guardado". Solo si la operación salió bien.
  Mientras dice "Copiado", el botón Copiar muestra una tilde.
- Línea de tiempo en la función pura `ToastAt(ms)`: entra subiendo 10 px en 180 ms, la tilde se dibuja entre los 120 y
  los 320 ms, y se desvanece entre los 1500 y los 1750 ms. Otra copia la reinicia.
- Se anima siempre, sin consultar la configuración de efectos de animación de Windows.
- No es una ventana ni un control: el panel y el lienzo pintan cada uno su parte. No cambia el foco, no captura el mouse
  y no aparece en la imagen copiada ni guardada.
- Un `Timer` de 15 ms corre solo mientras el aviso está a la vista.

## 5. Instalación (`install.ps1`)

- Compatible con Windows PowerShell 5.1. El archivo es solo ASCII: PowerShell 5.1 lee como ANSI un UTF-8 sin BOM.
- Instalar: publica un único `.exe` para `win-x64`, dependiente del runtime, y lo copia a
  `%LOCALAPPDATA%\Programs\Recortador`. Crea el acceso en el menú Inicio y abre la app.
  Si "Iniciar con Windows" ya estaba activado, lo apunta al nuevo `.exe`; nunca lo activa.
- Antes de copiar cierra la versión instalada (solo la de esa ruta) con el evento de salida, y espera hasta 60 s por si
  hay recortes sin guardar. Si no responde, fuerza el cierre.
- `-Uninstall`: cierra la app y borra el acceso, el valor de `Run` y la carpeta instalada.

## 6. Pruebas (`SelfTest.cs`)

`Recortador.exe --selftest` prueba el recorte, las marcas y los avisos (casi todas las funciones `internal static`), hace una captura real de la pantalla virtual,
escribe líneas `PASS` o `FAIL` y devuelve 0 solo si todo pasa.
