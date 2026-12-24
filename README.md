# Recortador

Recortador de pantalla para Windows, para quien quiere capturar una parte de la pantalla, marcarla y pegarla enseguida.

![Captura](docs/captura.png)

## Qué hace

- Se abre con Win+Shift+X desde cualquier programa y queda en la bandeja.
- Recorta un rectángulo, una ventana, la pantalla completa o una forma libre, con varios monitores.
- Permite esperar 3, 5 o 10 segundos antes de capturar.
- Copia el recorte al portapapeles apenas se abre el editor.
- Anota con lápiz, resaltador, flecha, rectángulo y texto. Tiene borrador, recorte, deshacer, rehacer y zoom.
- Guarda en PNG, JPEG, GIF o BMP.
- Sigue el tema claro u oscuro de Windows.
- Puede iniciarse con Windows.

## Cómo está hecho

C# y WinForms sobre .NET 11, sin paquetes NuGet y sin diseñador visual. La interfaz se dibuja con GDI+ y las funciones de Windows se llaman por P/Invoke.

- **Pantalla congelada.** Primero se captura todo con `BitBlt` y la selección se hace sobre esa imagen. Lo que se ve es lo que se recorta.
- **DPI por monitor y píxeles físicos.** La capa de selección ignora los cambios de DPI de Windows, para que un píxel de la capa sea un píxel de la captura aun con monitores de distinta escala.
- **Portapapeles sin `SetImage`.** Se publican `CF_DIB` y `PNG` como flujos de memoria. En las mediciones, `SetImage` perdía un bitmap entero de memoria en cada copia.
- **Zoom con interpolación bicúbica y repintado de la imagen completa.** Con vecino más cercano las letras salen desparejas, y dibujar solo la parte visible dejaba costuras.
- **Texto con vista previa exacta.** Un `TextBox` fuera de la vista recibe el teclado, y el lienzo pinta el texto con la misma función que genera el archivo final.
- **Trazos como datos.** Las anotaciones se guardan aparte de la imagen. Así funcionan el borrador, deshacer y rehacer.

El resto del diseño está en [SPEC.md](SPEC.md).

## Instalar

Requisitos:

- Windows de 64 bits (x64). Está pensado para Windows 11.
- SDK de .NET 11, con `dotnet` en el `PATH`.
- Windows PowerShell 5.1 o posterior.

Desde la carpeta del repositorio:

```powershell
# compilar
dotnet build -c Release

# instalar o actualizar
powershell -ExecutionPolicy Bypass -File .\install.ps1

# desinstalar
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Uninstall
```

El instalador compila por su cuenta, así que no hace falta compilar antes. Copia el programa a `%LOCALAPPDATA%\Programs\Recortador`, crea un acceso en el menú Inicio y lo abre. No pide permisos de administrador. El ejecutable instalado depende del runtime de escritorio de .NET 11, que viene con el SDK.

## Pruebas

```powershell
dotnet build -c Release
.\bin\Release\net11.0-windows\Recortador.exe --selftest | Out-Host
$LASTEXITCODE   # 0 si pasó todo
```

El programa es una aplicación de ventana: la barra `| Out-Host` hace que PowerShell espere y muestre la salida. Las pruebas necesitan una sesión de escritorio con algo en pantalla, porque hacen una captura real.

Cubren:

- La captura de la pantalla virtual y la lista de ventanas visibles.
- El recorte rectangular y el de forma libre.
- La geometría del borrador.
- El aplanado de trazos y texto sobre la imagen.
- Que un recorte guardado en PNG conserve cada píxel.
- La línea de tiempo del aviso de copiado.
- Los textos de modo y retraso.

No prueban la interfaz: ventanas, mouse, teclado, atajo, bandeja ni portapapeles.

## Límites

- La interfaz está solo en español.
- El atajo es Win+Shift+X y no se puede cambiar. Si otro programa lo usa, no funciona.
- El modo, el retraso, los colores y los grosores no se guardan entre sesiones.
- No graba video, no reconoce texto y no incluye el puntero del mouse en la captura.
- El modo Ventana recorta lo que se ve en pantalla: si algo tapa la ventana, sale tapada. Las ventanas sin título no se detectan.
- En forma libre, lo que queda fuera del contorno sale blanco, no transparente.
- Las anotaciones no se pueden mover ni editar después de confirmadas, solo borrar o deshacer. El borrador quita el trazo entero.
- Recortar dentro del editor fusiona las anotaciones con la imagen. Se puede deshacer mientras el editor siga abierto.
- El cambio de tema de Windows se toma recién al reiniciar el programa.

## In English

Recortador is a screen snipping tool for Windows with a built-in annotation editor. It is written in C# with WinForms on .NET 11, uses GDI+ and Win32 calls, and has no third-party packages. The user interface is in Spanish.
