<#
.SYNOPSIS
  Corre los tests del simulador (Robot Framework) y del panel web contra el firmware de referencia.

.EXAMPLE
  .\scripts\run_tests.ps1               # todas las suites de tests/
  .\scripts\run_tests.ps1 app           # solo tests/app.robot
  .\scripts\run_tests.ps1 panel         # solo el panel (tests/test_panel.py)
  .\scripts\run_tests.ps1 -ElfDir D:\otro\build\debug

.NOTES
  Requiere haber compilado antes el firmware de referencia (frdm_mcxn947_baremetal).
  Rutas (se pueden cambiar con variables de entorno):
    SIM_ELF_DIR  carpeta de los .elf  (por defecto ..\frdm_mcxn947_baremetal\build\debug)
    RENODE_DIR   Renode portable      (por defecto ..\tools\renode junto al repo)
    RENODE_VENV  venv con robot etc.  (por defecto ..\tools\renode-venv)
  Resultados: build\renode-results\report.html y log.html
#>
param([string[]]$Suites, [string]$ElfDir = $env:SIM_ELF_DIR)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..')

$renodeDir = $env:RENODE_DIR
if (-not $renodeDir) { $renodeDir = Join-Path $repo '..\tools\renode' }
$venv = $env:RENODE_VENV
if (-not $venv) { $venv = Join-Path $repo '..\tools\renode-venv' }

$runner = Join-Path $renodeDir 'renode-test.bat'
if (-not (Test-Path $runner)) {
    throw "No encuentro Renode en '$renodeDir'. Instala el portable (ver README.md) o define RENODE_DIR."
}
if (-not (Test-Path (Join-Path $venv 'Scripts\python.exe'))) {
    throw "No encuentro el venv de Python en '$venv'. Crealo (ver README.md) o define RENODE_VENV."
}

if (-not $ElfDir) { $ElfDir = Join-Path $repo '..\frdm_mcxn947_baremetal\build\debug' }
foreach ($elf in 'frdm_mcxn947_baremetal.elf', 'periph_demo.elf') {
    if (-not (Test-Path (Join-Path $ElfDir $elf))) {
        throw "Falta '$elf' en '$ElfDir'. Compila el firmware de referencia o indica -ElfDir."
    }
}
$env:SIM_ELF_DIR = (Resolve-Path $ElfDir).Path

$runPanel = (-not $Suites) -or ($Suites -contains 'panel')
$robot = @($Suites | Where-Object { $_ -and $_ -ne 'panel' })
$runRobot = (-not $Suites) -or $robot

# Rutas relativas al repo: run_tests.py de Renode corta las rutas en ':' (D:\...).
if ($Suites) {
    $files = @($robot | ForEach-Object { "tests\$_.robot" })
} else {
    $files = @(Get-ChildItem (Join-Path $repo 'tests\*.robot') | ForEach-Object { "tests\$($_.Name)" })
}

$results = 'build\renode-results'
New-Item -ItemType Directory -Force (Join-Path $repo $results) | Out-Null

# renode-test.bat usa el "python" del PATH; Robot falla con PYTHONIOENCODING raros.
$env:PATH = "$(Join-Path $venv 'Scripts');$env:PATH"
$env:PYTHONIOENCODING = 'utf-8'

Push-Location $repo
try {
    $code = 0
    if ($runRobot) {
        & $runner @files -r $results
        $code = $LASTEXITCODE
        Write-Host "Reporte: $(Join-Path $repo "$results\report.html")"
    }
    if ($runPanel) {
        $env:RENODE_DIR = (Resolve-Path $renodeDir).Path
        # Via cmd: en PowerShell 5.1, lo que unittest escribe en stderr parece un error.
        cmd /c "python tests\test_panel.py 2>&1"
        if ($LASTEXITCODE -ne 0) { $code = $LASTEXITCODE }
    }
} finally {
    Pop-Location
}
exit $code
