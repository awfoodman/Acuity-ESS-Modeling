# ESS Modeling - Windows Start Script

function Kill-PortProcess {
    param([int]$Port)
    $connection = Get-NetTCPConnection -LocalPort $Port -ErrorAction SilentlyContinue
    if ($connection) {
        $pid = $connection.OwningProcess | Select-Object -Unique
        foreach ($p in $pid) {
            Write-Host "Killing process $p using port $Port..."
            Stop-Process -Id $p -Force -ErrorAction SilentlyContinue
        }
    }
}

# Kill any existing processes on configured port
Kill-PortProcess -Port 6800

Write-Host "========================================"
Write-Host "        ESS Modeling"
Write-Host "========================================"

Write-Host "Cleaning project..."
dotnet clean Acuity.EssModeling/Acuity.EssModeling.csproj --verbosity quiet

Write-Host "Performing deep clean (removing bin/obj)..."
if (Test-Path "Acuity.EssModeling/bin") { Remove-Item -Recurse -Force "Acuity.EssModeling/bin" }
if (Test-Path "Acuity.EssModeling/obj") { Remove-Item -Recurse -Force "Acuity.EssModeling/obj" }

Write-Host "Building project..."
dotnet build Acuity.EssModeling/Acuity.EssModeling.csproj --verbosity minimal

if ($LASTEXITCODE -ne 0) {
    Write-Host "Build failed. Exiting."
    exit 1
}

Write-Host "----------------------------------------"
Write-Host "Starting ESS Modeling (Port 6800)..."

$appProcess = Start-Process -FilePath "dotnet" `
    -ArgumentList "run", "--project", "Acuity.EssModeling/Acuity.EssModeling.csproj" `
    -PassThru -NoNewWindow

Write-Host "Waiting for services to initialize..."
Start-Sleep -Seconds 5

Write-Host "Launching browser..."
Start-Process "http://localhost:6800"

Write-Host "----------------------------------------"
Write-Host "ESS Modeling: http://localhost:6800"
Write-Host "Press Ctrl+C to stop."
Write-Host "----------------------------------------"

try {
    $appProcess | Wait-Process
}
finally {
    Write-Host ""
    Write-Host "Stopping services..."
    if (!$appProcess.HasExited) {
        Stop-Process -Id $appProcess.Id -Force -ErrorAction SilentlyContinue
    }
}
