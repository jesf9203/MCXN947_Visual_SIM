# Cierra el Renode de una sesión de depuración (lanzado con --pid-file).
# Solo ese: usa el PID que guardó Renode y comprueba que siga siendo Renode.
param([Parameter(Mandatory)][string]$PidFile)

if (Test-Path $PidFile) {
    $id = [int](Get-Content $PidFile -TotalCount 1)
    $p = Get-Process -Id $id -ErrorAction SilentlyContinue
    if ($p -and $p.ProcessName -eq 'renode') { $p | Stop-Process -Force }
    Remove-Item $PidFile -ErrorAction SilentlyContinue
}
exit 0
