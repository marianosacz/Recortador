# MS: 2026-12-18: install.ps1 instala/actualiza Recortador; con -Uninstall lo quita.
# Compatible con Windows PowerShell 5.1. Solo ASCII (sin tildes) para evitar problemas de codificacion.
param(
    [switch]$Uninstall
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$AppName      = 'Recortador'
$InstallDir   = Join-Path $env:LOCALAPPDATA 'Programs\Recortador'
$InstalledExe = Join-Path $InstallDir 'Recortador.exe'
$ShortcutPath = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Recortador.lnk'
$RunKey       = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

# Procesos de Recortador cuyo ejecutable es el instalado (no otras copias).
function Get-InstalledProcesses {
    foreach ($p in @(Get-Process -Name $AppName -ErrorAction SilentlyContinue)) {
        $path = $null
        try { $path = $p.Path } catch { $path = $null }
        if ($path -eq $InstalledExe) { $p }
    }
}

function Stop-InstalledApp {
    $procs = @(Get-InstalledProcesses)
    if ($procs.Count -eq 0) { return }
    Write-Host 'Cerrando Recortador en ejecucion...'
    # MS: 2026-12-18: la app vive oculta en la bandeja (CloseMainWindow no hace nada); se le avisa por el evento de salida de Program.cs.
    # Si lo recibe, Application.Exit puede mostrar avisos de guardar: se espera hasta 60 s. Versiones viejas sin evento: 3 s y Stop-Process.
    $evt = $null
    $signaled = [System.Threading.EventWaitHandle]::TryOpenExisting('Local\Recortador-7d3f2a-exit', [ref]$evt)
    if ($signaled) { try { [void]$evt.Set() } finally { $evt.Dispose() } }
    $deadline = (Get-Date).AddSeconds($(if ($signaled) { 60 } else { 3 }))
    while ((Get-Date) -lt $deadline -and @(Get-InstalledProcesses).Count -gt 0) {
        Start-Sleep -Milliseconds 200
    }
    foreach ($p in @(Get-InstalledProcesses)) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
    }
    $deadline = (Get-Date).AddSeconds(5)
    while ((Get-Date) -lt $deadline -and @(Get-InstalledProcesses).Count -gt 0) {
        Start-Sleep -Milliseconds 200
    }
    if (@(Get-InstalledProcesses).Count -gt 0) {
        throw 'No se pudo cerrar Recortador. Cerralo manualmente e intenta de nuevo.'
    }
}

function Test-RunValue {
    return ($null -ne (Get-ItemProperty -Path $RunKey -Name $AppName -ErrorAction SilentlyContinue))
}

function New-AppShortcut {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $ShortcutPath) | Out-Null
    $shell = New-Object -ComObject WScript.Shell
    try {
        $lnk = $shell.CreateShortcut($ShortcutPath)
        $lnk.TargetPath = $InstalledExe
        $lnk.WorkingDirectory = $InstallDir
        $lnk.IconLocation = "$InstalledExe,0"
        $lnk.Description = 'Recortador - capturas de pantalla'
        $lnk.Save()
        # MS: 2026-12-22: el exe conserva su ruta: sin esto el Explorador sigue mostrando el icono viejo de su cache.
        & "$env:SystemRoot\System32\ie4uinit.exe" -show
    }
    finally {
        [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($shell)
    }
}

function Install-App {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -eq $dotnet) {
        throw 'No se encontro dotnet en el PATH. Instala el SDK de .NET e intenta de nuevo.'
    }

    $publishDir = Join-Path $PSScriptRoot 'bin\publish'
    Write-Host 'Compilando (dotnet publish)...'
    & dotnet publish "$PSScriptRoot\Recortador.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o "$publishDir"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish fallo (codigo $LASTEXITCODE)."
    }
    $built = Join-Path $publishDir 'Recortador.exe'
    if (-not (Test-Path -LiteralPath $built)) {
        throw "No se genero el ejecutable en $built."
    }

    Stop-InstalledApp

    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    Copy-Item -LiteralPath $built -Destination $InstalledExe -Force

    New-AppShortcut

    # Solo se reapunta el inicio con Windows si ya estaba activado; no se crea aqui.
    if (Test-RunValue) {
        Set-ItemProperty -Path $RunKey -Name $AppName -Value "`"$InstalledExe`" --tray"
    }

    Start-Process -FilePath $InstalledExe

    Write-Host ''
    Write-Host 'Recortador instalado correctamente.'
    Write-Host "  Ruta:    $InstalledExe"
    Write-Host "  Acceso:  $ShortcutPath"
    Write-Host '  Atajo:   Win+Shift+X'
}

function Uninstall-App {
    Stop-InstalledApp

    if (Test-Path -LiteralPath $ShortcutPath) {
        Remove-Item -LiteralPath $ShortcutPath -Force
    }

    if (Test-RunValue) {
        Remove-ItemProperty -Path $RunKey -Name $AppName -Force
    }

    if (Test-Path -LiteralPath $InstallDir) {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force
    }

    Write-Host 'Recortador desinstalado.'
}

try {
    if ($Uninstall) {
        Uninstall-App
    }
    else {
        Install-App
    }
}
catch {
    Write-Host "Error: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
