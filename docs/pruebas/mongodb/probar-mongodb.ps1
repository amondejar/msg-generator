# Prueba previa de MongoDB para Stratum: levanta un MongoDB en Docker, prueba lo que Stratum necesita y lo quita.
#   powershell -ExecutionPolicy Bypass -File docs\pruebas\mongodb\probar-mongodb.ps1
$ErrorActionPreference = 'Continue'
$nombre = 'stratum-prueba-mongodb'

$null = docker version 2>&1
if ($LASTEXITCODE -ne 0) { Write-Host 'Docker no esta en marcha: abrelo y repite.' -ForegroundColor Yellow; exit 1 }

$null = docker rm -f $nombre 2>&1   # el de una prueba anterior a medias
Write-Host 'Arrancando MongoDB (la primera vez descarga la imagen)...'
$salida = docker run -d --name $nombre -p 27117:27017 mongo:8 --replSet rs0 --bind_ip_all 2>&1
if ($LASTEXITCODE -ne 0) { $salida | ForEach-Object { "$_" } | Write-Host; exit 1 }
try {
    $listo = $false
    for ($i = 0; $i -lt 60 -and -not $listo; $i++) {
        Start-Sleep -Seconds 1
        $null = docker exec $nombre mongosh --quiet --eval 'rs.initiate()' 2>&1
        $estado = docker exec $nombre mongosh --quiet --eval 'db.hello().isWritablePrimary' 2>&1 | ForEach-Object { "$_" }
        $listo = ($estado -join ' ') -like '*true*'
    }
    if (-not $listo) { Write-Host 'MongoDB no ha llegado a estar listo:' -ForegroundColor Yellow; docker logs --tail 20 $nombre; exit 1 }
    dotnet run --project $PSScriptRoot
} finally {
    $null = docker rm -f $nombre 2>&1
}
