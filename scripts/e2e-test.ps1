# End to end (PowerShell 5.1 or 7+): generates a small system with Stratum, runs it for real (Aspire: Postgres and
# Kafka in Docker) and calls it through its gateway: create and read, validation, an event that reaches the other
# service, the initial load of a replica, Scalar through the gateway, and the backoffice in a real browser (signing in
# with Keycloak). It needs Docker Desktop (or Podman) running, nuget.org, Node.js 22+ (the backoffice) and Edge, Chrome
# or Chromium ($env:E2E_BROWSER = <executable> for another one); it takes a few minutes (the first time, pulling images).
#
# Usage (from the repo root):
#   powershell -ExecutionPolicy Bypass -File scripts\e2e-test.ps1          builds and packs Stratum first
#   scripts\e2e-test.ps1 -Stratum <stratum.dll> -Packages <folder>        (what smoke-test.ps1 passes)
#   -TimeoutSeconds 900                                                    to wait longer for the system
param(
    [string]$Stratum,
    [string]$Packages,
    [int]$TimeoutSeconds = 600
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
Add-Type -AssemblyName System.Net.Http

$Root = Split-Path -Parent $PSScriptRoot
$Work = Join-Path ([IO.Path]::GetTempPath()) ("stratum-e2e-" + [guid]::NewGuid().ToString('N'))
$AppHost = $null
$AppLog = Join-Path $Work 'apphost.log'
$Http = New-Object System.Net.Http.HttpClient
$Http.Timeout = [TimeSpan]::FromSeconds(30)
New-Item -ItemType Directory -Path $Work | Out-Null

function Pass([string]$msg) { Write-Host "  [OK]   $msg" -ForegroundColor Green }
function Fail([string]$msg) {
    Write-Host "  [FAIL] $msg" -ForegroundColor Red
    foreach ($log in $AppLog, "$AppLog.err") {
        if (Test-Path $log) { Write-Host "  --- $(Split-Path $log -Leaf) (last lines) ---"; Get-Content $log -Tail 40 | Out-String -Width 400 | Write-Host }
    }
    throw "End-to-end test failed: $msg"
}

# Runs dotnet, hides its output unless it fails (5.1 turns stderr lines into errors: relaxed here).
function Invoke-Dotnet {
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & dotnet @args 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $eap
    }
    if ($code -ne 0) {
        $out | Where-Object { $_ -match ' error ' } | Select-Object -Unique -First 20 | Out-String -Width 400 | Write-Host
        if (-not ($out | Where-Object { $_ -match ' error ' })) { $out | Select-Object -Last 30 | Out-String -Width 400 | Write-Host }
        Fail "dotnet $($args -join ' ') (exit $code)"
    }
}

# Runs dotnet and returns its output as text (exit code in $LASTEXITCODE).
function Get-DotnetOutput {
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & dotnet @args 2>&1 | ForEach-Object { "$_" }
    } finally {
        $ErrorActionPreference = $eap
    }
    return ($out -join "`n")
}

# An HTTP call that never throws for a status code: Status (0 when nothing answers), Body (text), Json, Location.
function Call([string]$Method, [string]$Url, [string]$Json = $null, [hashtable]$Headers = @{}) {
    $request = New-Object System.Net.Http.HttpRequestMessage((New-Object System.Net.Http.HttpMethod($Method)), $Url)
    if ($Json) { $request.Content = New-Object System.Net.Http.StringContent($Json, [Text.Encoding]::UTF8, 'application/json') }
    foreach ($name in $Headers.Keys) { $null = $request.Headers.TryAddWithoutValidation($name, [string]$Headers[$name]) }
    try {
        $response = $Http.SendAsync($request).GetAwaiter().GetResult()
    } catch {
        return [pscustomobject]@{ Status = 0; Body = $_.Exception.Message; Json = $null; Location = $null }
    }
    $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $parsed = $null
    if ($body -and $response.Content.Headers.ContentType -and $response.Content.Headers.ContentType.MediaType -like '*json*') {
        try { $parsed = $body | ConvertFrom-Json } catch { $parsed = $null }
    }
    $location = if ($response.Headers.Location) { $response.Headers.Location.ToString() } else { $null }
    $etag = if ($response.Headers.ETag) { $response.Headers.ETag.Tag.Trim('"') } else { $null }
    return [pscustomobject]@{ Status = [int]$response.StatusCode; Body = $body; Json = $parsed; Location = $location; ETag = $etag }
}

# The AppHost's databases and broker are persistent containers with data volumes (they outlive the run): the ones of
# this test (their volumes carry "E2e.AppHost") are removed before and after, so every run starts empty.
function Remove-E2eContainers([string]$runtime) {
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        foreach ($id in @(& $runtime ps -aq 2>$null)) {
            if (-not $id) { continue }
            $mounts = (& $runtime inspect --format '{{range .Mounts}}{{.Name}} {{.Source}} {{end}}' $id 2>$null | Out-String)
            if ($mounts -match '(?i)e2e\.apphost') { & $runtime rm -f $id *> $null }
        }
        foreach ($volume in @(& $runtime volume ls -q 2>$null)) {
            if ($volume -match '(?i)e2e\.apphost') { & $runtime volume rm -f $volume *> $null }
        }
    } finally {
        $ErrorActionPreference = $eap
    }
}

# What the container runtime has (every container: state, how long, labels, volumes), when the system doesn't start or
# Stratum can't find its database server: most of those failures come from Docker itself (stopped, out of disk or memory).
function Show-Containers([string]$runtime) {
    Write-Host '  --- containers ---'
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $runtime ps -a --no-trunc --format '{{.Names}} | {{.Image}} | {{.Status}} | {{.Labels}} | {{.Mounts}}' 2>&1 | ForEach-Object { "  $_" } | Out-String -Width 400 | Write-Host
        & $runtime system df 2>&1 | ForEach-Object { "  $_" } | Out-String -Width 400 | Write-Host
    } finally { $ErrorActionPreference = $eap }
}

function Short([string]$text) { if ($text -and $text.Length -gt 1500) { $text.Substring(0, 1500) + '...' } else { $text } }

try {
    Write-Host '> End to end (a system running for real)' -ForegroundColor Cyan
    $runtime = if ($env:DOTNET_ASPIRE_CONTAINER_RUNTIME) { $env:DOTNET_ASPIRE_CONTAINER_RUNTIME } else { 'docker' }
    $running = $false
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $runtime info *> $null; $running = $LASTEXITCODE -eq 0 } catch { $running = $false } finally { $ErrorActionPreference = $eap }
    if (-not $running) {
        Write-Host "  - $runtime isn't running: skipped (start Docker Desktop or Podman and run scripts\e2e-test.ps1)" -ForegroundColor Yellow
        return
    }
    if ($runtime -eq 'docker') {
        $eap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { $osType = (& docker info --format '{{.OSType}}' 2>$null | Out-String).Trim() } finally { $ErrorActionPreference = $eap }
        if ($osType -ne 'linux') {
            Write-Host '  - Docker runs Windows containers: skipped (Postgres and Kafka need Linux containers)' -ForegroundColor Yellow
            return
        }
    }

    if (-not $Stratum -or -not $Packages) {
        $Packages = Join-Path $Work 'packages'
        $sln = Join-Path $Root 'Stratum.slnx'
        Invoke-Dotnet build $sln -c Release -v q -nologo
        Invoke-Dotnet pack $sln -c Release --no-build -o $Packages -v q -nologo
        $globalLine = (& dotnet nuget locals global-packages --list | Out-String).Trim()
        $global = $globalLine.Substring($globalLine.IndexOf(':') + 1).Trim()
        $Stratum = Join-Path $Root 'src\Stratum.Cli\bin\Release\net10.0\stratum.dll'
        $version = (& dotnet $Stratum --version | Out-String).Trim()
        # Only this version: other services on this machine may use the others.
        Get-ChildItem $global -Directory -Filter 'stratumkit.*' -ErrorAction SilentlyContinue | ForEach-Object { Join-Path $_.FullName $version } | Where-Object { Test-Path $_ } | Remove-Item -Recurse -Force
    }

    # The system: Catalog (vertical slice) publishes Product; Orders (clean-ddd) keeps a replica of it; a gateway in front.
    $sys = Join-Path $Work 'e2e'
    New-Item -ItemType Directory -Path $sys | Out-Null
    $catalog = Join-Path $sys 'catalog'
    $orders = Join-Path $sys 'orders'
    Invoke-Dotnet $Stratum new Catalog -o $catalog --package-source $Packages --no-tests
    Invoke-Dotnet $Stratum add entity Product --props 'Name:string, Price:decimal' --path $catalog
    Invoke-Dotnet $Stratum rule set Product.Name --min-length 2 --path $catalog
    Invoke-Dotnet $Stratum messaging on --broker kafka --path $catalog
    Invoke-Dotnet $Stratum events on Product --path $catalog
    Invoke-Dotnet $Stratum cache on --path $catalog
    Invoke-Dotnet $Stratum entity audit Product --path $catalog
    Invoke-Dotnet $Stratum new Orders -o $orders --architecture clean-ddd --package-source $Packages --no-tests
    Invoke-Dotnet $Stratum enum add OrderStatus --values 'Draft, Confirmed, Cancelled' --path $orders
    Invoke-Dotnet $Stratum add entity Order --props 'ProductId:guid, Quantity:int, Status:OrderStatus' --path $orders
    Invoke-Dotnet $Stratum entity operation add Order Confirm --path $orders
    Invoke-Dotnet $Stratum entity operation add Order Cancel --params 'Reason:string' --path $orders
    Invoke-Dotnet $Stratum entity lifecycle Order --state Status --transition 'Confirm: Draft -> Confirmed' --transition 'Cancel: Draft, Confirmed -> Cancelled' --path $orders
    Invoke-Dotnet $Stratum entity audit Order --path $orders
    Invoke-Dotnet $Stratum messaging on --broker kafka --path $orders
    Invoke-Dotnet $Stratum replica add $catalog Product --fields 'Name, Price' --path $orders
    $mailer = Join-Path $sys 'mailer'
    Invoke-Dotnet $Stratum new Mailer -o $mailer --worker --package-source $Packages --no-tests
    Invoke-Dotnet $Stratum messaging on --broker kafka --path $mailer
    Invoke-Dotnet $Stratum subscribe $catalog Product.Created --path $mailer
    Invoke-Dotnet $Stratum job add Digest --every 1h --path $mailer
    Invoke-Dotnet $Stratum aspire --name E2e --path $sys
    Invoke-Dotnet $Stratum gateway on --path $sys
    # The backoffice signs in through the gateway (BFF) with the system's Keycloak (user demo / demo).
    Invoke-Dotnet $Stratum identity keycloak --path $sys
    Invoke-Dotnet $Stratum gateway on bff --path $sys
    Invoke-Dotnet $Stratum backoffice on --path $sys
    # And on its own server ("aspire deploy" there): Caddy with HTTPS, Keycloak at /auth, Grafana (checked with "aspire publish").
    Invoke-Dotnet $Stratum deploy add docker --public-url https://127-0-0-1.sslip.io --path $sys
    Invoke-Dotnet $Stratum deploy monitoring on --path $sys
    Pass 'generated: Catalog (publishes Product), Orders (replica of Product), Mailer (worker), gateway, Keycloak, backoffice and AppHost'

    $appHostDir = Join-Path $sys 'E2e.AppHost'
    Invoke-Dotnet build $appHostDir -c Debug -v q -nologo
    Pass 'the AppHost builds (services and gateway)'

    # The system on its server (stratum deploy add docker --public-url): what "aspire publish" writes for it, without Docker.
    $publish = Join-Path $Work 'publish'
    Push-Location $appHostDir
    try {
        Invoke-Dotnet (Join-Path $appHostDir 'bin\Debug\net10.0\E2e.AppHost.dll') --operation publish --step publish --output-path $publish
    } finally {
        Pop-Location
    }
    $publishCheck = & node (Join-Path $Root 'scripts\e2e-publish-check.mjs') $publish https://127-0-0-1.sslip.io $appHostDir (Join-Path $sys 'E2e.Gateway') e2e monitoring 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -eq 0) {
        Pass 'on its server (aspire publish): only Caddy public (HTTPS), Keycloak at /auth with the server''s realm and passwords, the backoffice built into the gateway, Grafana with every service''s telemetry'
    } else { $publishCheck | ForEach-Object { Write-Host $_ }; Fail 'the system on its server' }

    # Deployed, the gateway serves the backoffice's build (wwwroot/backoffice, made just now by "aspire publish"): its pages
    # load index.html, its files are themselves (JavaScript, not index.html again). The gateway alone, as in Production.
    $gwPort = 5395
    $gwDir = Join-Path $sys 'E2e.Gateway'
    $saved = @{ Urls = $env:ASPNETCORE_URLS; Environment = $env:ASPNETCORE_ENVIRONMENT }
    $env:ASPNETCORE_URLS = "http://127.0.0.1:$gwPort"
    $env:ASPNETCORE_ENVIRONMENT = 'Production'
    $gwLog = Join-Path $Work 'gateway-alone.log'
    $gw = Start-Process -FilePath 'dotnet' -ArgumentList @((Join-Path $gwDir 'bin\Debug\net10.0\E2e.Gateway.dll')) -WorkingDirectory $gwDir `
        -RedirectStandardOutput $gwLog -RedirectStandardError (Join-Path $Work 'gateway-alone.err.log') -PassThru -NoNewWindow
    $env:ASPNETCORE_URLS = $saved.Urls
    $env:ASPNETCORE_ENVIRONMENT = $saved.Environment
    $gwIndex = ''
    $gwJs = ''
    $gwJsType = ''
    $gwRoute = ''
    try {
        for ($i = 0; $i -lt 60; $i++) {
            try { $gwIndex = (Invoke-WebRequest "http://127.0.0.1:$gwPort/backoffice/" -UseBasicParsing -TimeoutSec 5).Content; break } catch { Start-Sleep -Seconds 1 }
        }
        if ($gwIndex -match '/backoffice/assets/[^"]+\.js') { $gwJs = $Matches[0] }
        if ($gwJs) {
            try { $gwJsType = (Invoke-WebRequest "http://127.0.0.1:$gwPort$gwJs" -UseBasicParsing -TimeoutSec 5).Headers['Content-Type'] } catch { $gwJsType = "$_" }
        }
        try { $gwRoute = (Invoke-WebRequest "http://127.0.0.1:$gwPort/backoffice/orders/42" -UseBasicParsing -TimeoutSec 5).Content } catch { $gwRoute = '' }
    } finally {
        if (-not $gw.HasExited) { Stop-Process -Id $gw.Id -Force -ErrorAction SilentlyContinue }
    }
    if ($gwJs -and "$gwJsType" -like '*javascript*' -and "$gwRoute".Contains($gwJs)) {
        Pass "deployed, the gateway serves the backoffice's build: its files as themselves ($gwJsType), its routes with its index.html"
    } else {
        Write-Host "index: $gwIndex"
        Write-Host "$gwJs -> $gwJsType"
        if (Test-Path $gwLog) { Get-Content $gwLog -Tail 20 | ForEach-Object { Write-Host $_ } }
        Fail 'the gateway serves the backoffice''s build'
    }

    # Run the AppHost as its launch profile says (dashboard without login), from its folder; the projects with their
    # "http" profile (the gateway also has "https": no development certificate needed).
    $hostProfile = (Get-Content (Join-Path $appHostDir 'Properties\launchSettings.json') -Raw | ConvertFrom-Json).profiles.http
    $gatewayProfile = (Get-Content (Join-Path $sys 'E2e.Gateway\Properties\launchSettings.json') -Raw | ConvertFrom-Json).profiles.http
    $gateway = ($gatewayProfile.applicationUrl -split ';')[0].TrimEnd('/')
    $workerProfile = (Get-Content (Join-Path $mailer 'src\Mailer.Api\Properties\launchSettings.json') -Raw | ConvertFrom-Json).profiles.http
    $worker = ($workerProfile.applicationUrl -split ';')[0].TrimEnd('/')   # not behind the gateway
    $variables = @{ ASPNETCORE_URLS = $hostProfile.applicationUrl; DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS = 'true'; DOTNET_LAUNCH_PROFILE = 'http' }
    foreach ($p in $hostProfile.environmentVariables.PSObject.Properties) { $variables[$p.Name] = [string]$p.Value }
    function Start-AppHost {
        $saved = @{}
        foreach ($name in $variables.Keys) { $saved[$name] = [Environment]::GetEnvironmentVariable($name); [Environment]::SetEnvironmentVariable($name, $variables[$name]) }
        try {
            return Start-Process -FilePath 'dotnet' -ArgumentList (Join-Path $appHostDir 'bin\Debug\net10.0\E2e.AppHost.dll') `
                -WorkingDirectory $appHostDir -RedirectStandardOutput $AppLog -RedirectStandardError "$AppLog.err" -PassThru -NoNewWindow
        } finally {
            foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
        }
    }
    # The ports of the test's projects (launchSettings) have to be free: a service of yours with the same name (Catalog,
    # Orders...) gets the same development port, and if your system is running the test would talk to it instead.
    $busy = @()
    foreach ($settings in Get-ChildItem $sys -Recurse -Filter 'launchSettings.json' | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }) {
        $profile = (Get-Content $settings.FullName -Raw | ConvertFrom-Json).profiles.http
        if (-not $profile -or -not $profile.applicationUrl) { continue }
        foreach ($url in ($profile.applicationUrl -split ';')) {
            $port = ([Uri]$url).Port
            $listener = New-Object System.Net.Sockets.TcpListener([Net.IPAddress]::Loopback, $port)
            try { $listener.Start(); $listener.Stop() } catch { $busy += "$port ($(Split-Path (Split-Path (Split-Path $settings.FullName)) -Leaf))" }
        }
    }
    $listener = New-Object System.Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 8180)   # the system's Keycloak (a fixed port)
    try { $listener.Start(); $listener.Stop() } catch { $busy += '8180 (Keycloak)' }
    if ($busy.Count -gt 0) {
        Fail "these ports are in use by another program, probably your own system running (Aspire, the Studio): $($busy -join ', '). Stop it and run the test again"
    }
    Remove-E2eContainers $runtime   # leftovers of an earlier run (its data would be here)
    $AppHost = Start-AppHost

    Write-Host "  ... waiting for the system on $gateway (the first time Docker pulls Postgres and Kafka)"
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $started = Get-Date
    $nextNote = 60
    $ready = $false
    while ((Get-Date) -lt $deadline) {
        if ($AppHost.HasExited) { Fail "the AppHost stopped (exit $($AppHost.ExitCode))" }
        if ((Call GET "$gateway/health/ready").Status -eq 200 -and (Call GET "$gateway/services/catalog/health/ready").Status -eq 200 `
            -and (Call GET "$gateway/services/orders/health/ready").Status -eq 200 -and (Call GET "$worker/health/ready").Status -eq 200 `
            -and (Call GET "$gateway/backoffice/").Status -eq 200) { $ready = $true; break }
        $elapsed = [int]((Get-Date) - $started).TotalSeconds
        if ($elapsed -ge $nextNote) { Write-Host "  ... ${elapsed}s"; $nextNote += 60 }
        Start-Sleep -Seconds 5
    }
    if (-not $ready) {
        foreach ($url in @("$gateway/health/ready", "$gateway/services/catalog/health/ready", "$gateway/services/orders/health/ready", "$worker/health/ready", "$gateway/backoffice/")) {
            $check = Call GET $url
            Write-Host "  $url -> $($check.Status) $(Short $check.Body)"
        }
        Show-Containers $runtime
        Fail "the system isn't ready after ${TimeoutSeconds}s"
    }
    Pass 'running: gateway, Catalog, Orders, the Mailer worker and the backoffice ready (Postgres, Kafka and Keycloak in containers)'

    # Create and read through the gateway; the Location points to the gateway (the service knows it's behind it).
    $created = Call POST "$gateway/api/v1/products" '{"name":"Lamp","price":19.5}'
    if ($created.Status -ne 201) { Fail "POST /api/v1/products through the gateway: $($created.Status) $(Short $created.Body)" }
    $product = $created.Json.id
    $read = Call GET $created.Location
    if ($created.Location -eq "$gateway/api/v1/products/$product" -and $read.Status -eq 200 -and $read.Json.name -eq 'Lamp') {
        Pass "create and read through the gateway (Location: $($created.Location))"
    } else { Fail "Location/read: '$($created.Location)' $($read.Status)" }

    # Cache (Catalog: stratum cache on; Redis in a container): the reads are cached and saving a change forgets them.
    $null = Call GET "$gateway/api/v1/products/$product"
    $null = Call GET "$gateway/api/v1/products"
    $put = Call PUT "$gateway/api/v1/products/$product" '{"name":"Lamp XL","price":21}'
    $again = Call GET "$gateway/api/v1/products/$product"
    $page = Call GET "$gateway/api/v1/products"
    $listed = @($page.Json.items | Where-Object { $_.id -eq $product })
    if ($put.Status -eq 204 -and $again.Status -eq 200 -and $again.Json.name -eq 'Lamp XL' -and $listed.Count -eq 1 -and $listed[0].name -eq 'Lamp XL') {
        Pass 'cache (Redis): reads cached; after a change, the item and the list show the new data'
    } else { Fail "cache: $($put.Status) $(Short $put.Body) / $($again.Status) $(Short $again.Body)" }

    $invalid = Call POST "$gateway/api/v1/products" '{"name":"x","price":1}'
    if ($invalid.Status -eq 400) { Pass 'validation: 400 through the gateway' } else { Fail "validation: $($invalid.Status) $(Short $invalid.Body)" }

    $order = Call POST "$gateway/api/v1/orders" ('{"productId":"' + $product + '","quantity":2}')
    $list = Call GET "$gateway/api/v1/orders"
    if ($order.Status -eq 201 -and $list.Status -eq 200 -and @($list.Json.items | Where-Object { $_.id -eq $order.Json.id }).Count -eq 1) { Pass 'the clean-ddd service through the same gateway' } else {
        Fail "orders: $($order.Status) $(Short $order.Body) / $($list.Status) $(Short $list.Body)"
    }

    # Optimistic concurrency (0.73): GET gives the row version (ETag and rowVersion); a change with it saves and returns the
    # new one; a change or a delete with an old one is refused (412) and overwrites nothing.
    $v1 = Call GET "$gateway/api/v1/products/$product"
    $saved = Call PUT "$gateway/api/v1/products/$product" '{"name":"Lamp XXL","price":22}' @{ 'If-Match' = '"' + $v1.Json.rowVersion + '"' }
    $stale = Call PUT "$gateway/api/v1/products/$product" '{"name":"Lost","price":1}' @{ 'If-Match' = '"' + $v1.Json.rowVersion + '"' }
    $staleDelete = Call DELETE "$gateway/api/v1/products/$product" $null @{ 'If-Match' = '"' + $v1.Json.rowVersion + '"' }
    $now = Call GET "$gateway/api/v1/products/$product"
    $orderRead = Call GET "$gateway/api/v1/orders/$($order.Json.id)"
    $orderDelete = Call DELETE "$gateway/api/v1/orders/$($order.Json.id)" $null @{ 'If-Match' = '"' + $orderRead.Json.rowVersion + '9"' }
    $orderAgain = Call GET "$gateway/api/v1/orders/$($order.Json.id)"
    if ($v1.Status -eq 200 -and $v1.ETag -and $v1.ETag -eq $v1.Json.rowVersion -and $saved.Status -eq 204 -and $saved.ETag -and $saved.ETag -ne $v1.ETag `
        -and $stale.Status -eq 412 -and $staleDelete.Status -eq 412 -and $now.Json.name -eq 'Lamp XXL' -and $now.Json.rowVersion -eq $saved.ETag `
        -and $orderRead.Json.rowVersion -and $orderDelete.Status -eq 412 -and $orderAgain.Status -eq 200) {
        Pass 'concurrency: ETag/rowVersion; If-Match saves while it matches, an old one is refused (412) in both architectures'
    } else { Fail "concurrency: $($v1.Status)/$($v1.ETag) $($saved.Status)/$($saved.ETag) $($stale.Status) $($staleDelete.Status) $($orderDelete.Status) $(Short $stale.Body)" }

    # Lifecycle (0.74): a new order starts in Draft; an operation outside its states is refused (422) and changes nothing,
    # inside them it moves the state; an update can't change it.
    $orderUrl = "$gateway/api/v1/orders/$($order.Json.id)"
    $draft = Call GET $orderUrl
    $confirm = Call POST "$orderUrl/confirm" '{}'
    $confirmed = Call GET $orderUrl
    $confirmAgain = Call POST "$orderUrl/confirm" '{}'
    $backToDraft = Call PUT $orderUrl ('{"productId":"' + $product + '","quantity":3,"status":"Draft"}')
    $cancel = Call POST "$orderUrl/cancel" '{"reason":"No stock"}'
    $cancelAgain = Call POST "$orderUrl/cancel" '{"reason":"Again"}'
    $cancelled = Call GET $orderUrl
    if ($draft.Json.status -eq 'Draft' -and $confirm.Status -eq 204 -and $confirmed.Json.status -eq 'Confirmed' `
        -and $confirmAgain.Status -eq 422 -and $confirmAgain.Body -like '*Confirm needs Status Draft (it is Confirmed)*' -and $backToDraft.Status -eq 422 `
        -and $cancel.Status -eq 204 -and $cancelAgain.Status -eq 422 -and $cancelled.Json.status -eq 'Cancelled' -and $cancelled.Json.quantity -eq 2) {
        Pass 'lifecycle: Draft -> Confirm -> Cancel; outside its states an operation (or an update of the state) is 422'
    } else { Fail "lifecycle: $($draft.Json.status) $($confirm.Status) $($confirmed.Json.status) $($confirmAgain.Status) $($backToDraft.Status) $($cancel.Status) $($cancelAgain.Status) $(Short $confirmAgain.Body)" }

    # Change history (0.76): each change of Product (vertical) and Order (clean-ddd), newest first, field by field.
    $productHistory = Call GET "$gateway/api/v1/products/$product/history"
    $orderHistory = Call GET "$orderUrl/history"
    $ph = @($productHistory.Json)
    $oh = @($orderHistory.Json)
    $nameChanges = @($ph | Where-Object { $_.action -eq 'Updated' -and $_.changes.Name } | ForEach-Object { $_.changes.Name.after })
    $statusChanges = @($oh | Where-Object { $_.action -eq 'Updated' -and $_.changes.Status })
    if ($productHistory.Status -eq 200 -and $ph.Count -ge 2 -and $ph[-1].action -eq 'Created' -and $ph[-1].changes.Name.after -eq 'Lamp' -and $nameChanges -contains 'Lamp XL' `
        -and $orderHistory.Status -eq 200 -and $oh[0].action -eq 'Updated' -and $oh[0].changes.Status.before -eq 'Confirmed' -and $oh[0].changes.Status.after -eq 'Cancelled' `
        -and $oh[-1].action -eq 'Created' -and $statusChanges.Count -eq 2) {
        Pass 'audit: the history of Product and Order (who, when, each field before and after), newest first'
    } else { Fail "audit: $($productHistory.Status) $($orderHistory.Status) $(Short $productHistory.Body) $(Short $orderHistory.Body)" }

    # The backoffice in a real browser (playwright-core with the Edge or Chrome installed): sign in with Keycloak, create,
    # validate and edit, the history, two users saving the same product (412), an order's lifecycle and a delete.
    if (-not (Get-Command node -ErrorAction SilentlyContinue)) { Fail 'the backoffice in a browser needs Node.js 22+' }
    $npm = Get-Command npm.cmd -ErrorAction SilentlyContinue
    if (-not $npm) { $npm = Get-Command npm -ErrorAction SilentlyContinue }
    $pw = Join-Path $Work 'playwright'
    New-Item -ItemType Directory -Path $pw -Force | Out-Null
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        Push-Location $pw
        & $npm.Source init -y *> $null
        $npmOut = & $npm.Source install --no-audit --no-fund playwright-core@1 2>&1 | ForEach-Object { "$_" }
        $npmCode = $LASTEXITCODE
    } finally { Pop-Location; $ErrorActionPreference = $eap }
    if ($npmCode -ne 0) { $npmOut | Select-Object -Last 20 | Out-String -Width 400 | Write-Host; Fail 'npm install playwright-core' }
    Copy-Item (Join-Path $PSScriptRoot 'e2e-backoffice.mjs') $pw
    $boShots = Join-Path ([IO.Path]::GetTempPath()) 'stratum-e2e-backoffice'   # outside the work folder: it stays (its screenshots)
    $boVariables = @{ GATEWAY = $gateway; OUT = $boShots; ASCII = '1'; BROWSER = $env:E2E_BROWSER }
    $boSaved = @{}
    foreach ($name in $boVariables.Keys) { $boSaved[$name] = [Environment]::GetEnvironmentVariable($name); [Environment]::SetEnvironmentVariable($name, $boVariables[$name]) }
    $ErrorActionPreference = 'Continue'
    try {
        $boLines = & node (Join-Path $pw 'e2e-backoffice.mjs') 2>&1 | ForEach-Object { "$_" }
        $boCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $eap
        foreach ($name in $boSaved.Keys) { [Environment]::SetEnvironmentVariable($name, $boSaved[$name]) }
    }
    foreach ($line in $boLines) {
        if ($line -match '^\s*PASS (.*)$') { Pass $Matches[1] } else { Write-Host $line }
    }
    if ($boCode -eq 3) {
        Write-Host '  - backoffice in a browser: skipped (no Edge, Chrome or Chromium; $env:E2E_BROWSER = <executable>)' -ForegroundColor Yellow
    } elseif ($boCode -ne 0) {
        Fail "backoffice in a browser (screenshots in $boShots)"
    }

    # The event reaches Orders (Kafka, inbox) and its handler keeps the replica.
    $processed = $false
    $last = $null
    for ($i = 0; $i -lt 30 -and -not $processed; $i++) {
        $last = Call GET "$gateway/services/orders/_stratum/messaging?minutes=15"
        if ($last.Status -eq 200 -and $last.Json) {
            $processed = @($last.Json.received | Where-Object { $_.topic -like '*product*' -and $_.status -eq 'processed' }).Count -gt 0
        }
        if (-not $processed) { Start-Sleep -Seconds 2 }
    }
    if ($processed) { Pass 'event: ProductCreated published by Catalog, processed by Orders' } else { Fail "event not processed: $($last.Status) $(Short $last.Body)" }

    # The same event reaches the worker (its own consumer group and inbox); it has no public API.
    $processed = $false
    for ($i = 0; $i -lt 30 -and -not $processed; $i++) {
        $last = Call GET "$worker/_stratum/messaging?minutes=15"
        if ($last.Status -eq 200 -and $last.Json) {
            $processed = @($last.Json.received | Where-Object { $_.topic -like '*product*' -and $_.status -eq 'processed' }).Count -gt 0
        }
        if (-not $processed) { Start-Sleep -Seconds 2 }
    }
    if ($processed -and (Call GET "$worker/api/v1/ping").Status -eq 404) {
        Pass 'worker: ProductCreated processed by Mailer (no API: /api/v1/ping is 404)'
    } else { Fail "worker: $($last.Status) $(Short $last.Body)" }

    # Initial load of the replica: reads Catalog's API (the AppHost gives the address).
    $load = Call POST "$gateway/services/orders/_stratum/replicas/catalog/product/load"
    if ($load.Status -eq 200 -and $load.Json.read -ge 1) { Pass "replica: initial load from Catalog's API ($($load.Json.read) read)" } else {
        Fail "replica load: $($load.Status) $(Short $load.Body)"
    }

    # Scalar through the gateway: the OpenAPI document points to the gateway, so "Send" doesn't hit CORS.
    $openApi = Call GET "$gateway/services/catalog/openapi/v1.json"
    $scalar = Call GET "$gateway/services/catalog/scalar"
    $server = if ($openApi.Json -and $openApi.Json.servers) { @($openApi.Json.servers)[0].url } else { $null }
    if ($openApi.Status -eq 200 -and $server -eq "$gateway/services/catalog" -and $scalar.Status -eq 200) {
        Pass "Scalar through the gateway: its OpenAPI points to $server"
    } else { Fail "openapi through the gateway: $($openApi.Status) server '$server', scalar $($scalar.Status)" }

    # The same system as a modular monolith ("stratum monolith on"): every service runs inside the gateway's process as
    # a module, their events go between them in the process (no Kafka) and their tables live in one database (e2e-db),
    # each module in its schema (catalog, orders, mailer).
    Stop-Process -Id $AppHost.Id -Force -ErrorAction SilentlyContinue   # Aspire's orchestrator stops the projects
    Start-Sleep -Seconds 10
    Invoke-Dotnet $Stratum monolith on --path $sys
    Invoke-Dotnet build $appHostDir -c Debug -v q -nologo
    Pass 'monolith: generated and built (the gateway runs Catalog, Orders and Mailer as modules)'
    $AppHost = Start-AppHost
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $ready = $false
    while ((Get-Date) -lt $deadline) {
        if ($AppHost.HasExited) { Fail "the AppHost stopped (monolith, exit $($AppHost.ExitCode))" }
        $health = Call GET "$gateway/health/ready"
        if ($health.Status -eq 200) { $ready = $true; break }   # the gateway is ready when every module is
        Start-Sleep -Seconds 5
    }
    if (-not $ready) { Show-Containers $runtime; Fail "the monolith isn't ready after ${TimeoutSeconds}s: $(Short $health.Body)" }
    Pass 'monolith running: one process, ready when its modules are'

    $desk = Call POST "$gateway/api/v1/products" '{"name":"Desk","price":120}'
    if ($desk.Status -ne 201) { Fail "monolith: POST /api/v1/products: $($desk.Status) $(Short $desk.Body)" }
    $monolithOrder = Call POST "$gateway/api/v1/orders" ('{"productId":"' + $desk.Json.id + '","quantity":1}')
    $monolithOrders = Call GET "$gateway/api/v1/orders"
    if ($monolithOrder.Status -eq 201 -and $monolithOrders.Status -eq 200 -and $monolithOrders.Json.total -ge 1) { Pass 'monolith: products and orders through the same gateway' }
    else { Fail "monolith orders: $($monolithOrder.Status) $(Short $monolithOrder.Body)" }
    $schemas = ''
    $schemaLog = @()
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        foreach ($id in @(& $runtime ps -q 2>$null)) {
            $info = (& $runtime inspect --format '{{.Config.Image}} {{range .Mounts}}{{.Name}} {{end}}' $id 2>$null | Out-String)
            if ($info -match '(?i)postgres.*e2e\.apphost') {
                # psql inside the container with the container's own password (Aspire turns off local trust). The SQL goes
                # through stdin and the sh -c script has no double quotes: PowerShell 5.1 drops them from native arguments.
                $rows = @('select schema_name from information_schema.schemata order by 1;' |
                    & $runtime exec -i $id sh -c 'PGPASSWORD=$POSTGRES_PASSWORD psql -U ${POSTGRES_USER:-postgres} -d e2e-db -At' 2>&1 | ForEach-Object { "$_".Trim() })
                $found = (@($rows | Where-Object { $_ -in 'catalog', 'mailer', 'orders' }) -join ',')
                $schemaLog += "$id ($($info.Trim())): $($rows -join ' | ')"
                if ($found.Length -gt $schemas.Length) { $schemas = $found }
            }
        }
    } finally { $ErrorActionPreference = $eap }
    if ($schemas -eq 'catalog,mailer,orders') { Pass 'monolith: one database (e2e-db), a schema per module (catalog, mailer, orders)' }
    else { Fail "monolith schemas: '$schemas' / $(if ($schemaLog.Count -eq 0) { 'no PostgreSQL container of e2e.apphost running' } else { $schemaLog -join ' ;; ' })" }
    $inProcess = $false
    for ($i = 0; $i -lt 30 -and -not $inProcess; $i++) {
        $orders = Call GET "$gateway/services/orders/_stratum/messaging?minutes=15"
        $mail = Call GET "$worker/_stratum/messaging?minutes=15"
        if ($orders.Status -eq 200 -and $mail.Status -eq 200 -and $orders.Json.broker -eq 'in-process') {
            $inProcess = @($mail.Json.received | Where-Object { $_.topic -like '*product*' -and $_.status -eq 'processed' }).Count -ge 1
        }
        if (-not $inProcess) { Start-Sleep -Seconds 2 }
    }
    if ($inProcess) { Pass "monolith: ProductCreated ($($desk.Json.id)) reaches the other modules inside the process (broker: in-process)" }
    else { Fail "monolith events: $($orders.Status) $(Short $orders.Body) / $($mail.Status) $(Short $mail.Body)" }

    # One module out ("stratum monolith extract Orders --move-data"): Orders becomes a microservice next to the monolith,
    # with its schema in its own database (orders-db); its events, and the other modules', go through Kafka again.
    Stop-Process -Id $AppHost.Id -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 10
    $extracted = Get-DotnetOutput $Stratum monolith extract Orders --move-data --yes --path $sys
    if ($LASTEXITCODE -ne 0 -or -not $extracted.Contains('Orders: esquema orders movido de e2e-db a orders-db')) {
        $extracted | Out-String -Width 400 | Write-Host
        Show-Containers $runtime
        Fail 'stratum monolith extract Orders --move-data'
    }
    Invoke-Dotnet build $appHostDir -c Debug -v q -nologo
    $AppHost = Start-AppHost
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if ($AppHost.HasExited) { Fail "the AppHost stopped (Orders out of the monolith, exit $($AppHost.ExitCode))" }
        if ((Call GET "$gateway/health/ready").Status -eq 200 -and (Call GET "$gateway/services/orders/health/ready").Status -eq 200) { break }
        Start-Sleep -Seconds 5
    }
    $outOrder = Call GET "$gateway/api/v1/orders/$($monolithOrder.Json.id)"
    if ($outOrder.Status -eq 200) { Pass 'monolith extract: Orders is a microservice next to the monolith, with the order created inside it (its data moved to orders-db)' }
    else { Fail "extracted Orders: $($outOrder.Status) $(Short $outOrder.Body)" }
    $lamp = Call POST "$gateway/api/v1/products" '{"name":"Lamp","price":35}'
    if ($lamp.Status -ne 201) { Fail "hybrid: POST /api/v1/products: $($lamp.Status) $(Short $lamp.Body)" }
    $viaKafka = $false
    for ($i = 0; $i -lt 45 -and -not $viaKafka; $i++) {
        $orders = Call GET "$gateway/services/orders/_stratum/messaging?minutes=15"
        if ($orders.Status -eq 200 -and $orders.Json.broker -eq 'kafka') {
            $viaKafka = @($orders.Json.received | Where-Object { $_.topic -like '*product*' -and $_.status -eq 'processed' }).Count -ge 1
        }
        if (-not $viaKafka) { Start-Sleep -Seconds 2 }
    }
    if ($viaKafka) { Pass "hybrid: ProductCreated ($($lamp.Json.id)) goes from the Catalog module to the extracted Orders through Kafka" }
    else { Fail "hybrid events: $($orders.Status) $(Short $orders.Body)" }

    # Back to microservices with the data ("stratum monolith off --move-data"): each module still inside moves its schema
    # from e2e-db to its own database, with its migrations' history; Orders already has its own.
    Stop-Process -Id $AppHost.Id -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 10
    $moved = Get-DotnetOutput $Stratum monolith off --move-data --yes --path $sys
    if ($LASTEXITCODE -ne 0 -or -not $moved.Contains('Catalog: esquema catalog movido de e2e-db a catalog-db') -or $moved.Contains('Orders: esquema')) { $moved | Out-String -Width 400 | Write-Host; Fail 'stratum monolith off --move-data' }
    Invoke-Dotnet build $appHostDir -c Debug -v q -nologo
    $AppHost = Start-AppHost
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if ($AppHost.HasExited) { Fail "the AppHost stopped (back to microservices, exit $($AppHost.ExitCode))" }
        if ((Call GET "$gateway/services/orders/health/ready").Status -eq 200 -and (Call GET "$gateway/services/catalog/health/ready").Status -eq 200) { break }
        Start-Sleep -Seconds 5
    }
    $backOrder = Call GET "$gateway/api/v1/orders/$($monolithOrder.Json.id)"
    $backProduct = Call GET "$gateway/api/v1/products/$($desk.Json.id)"
    if ($backOrder.Status -eq 200 -and $backProduct.Status -eq 200) {
        Pass 'monolith off --move-data: back to microservices, the order and the product created in the monolith are in their own databases'
    } else { Fail "data after moving back: $($backOrder.Status) $($backProduct.Status) $(Short $backOrder.Body)" }

    Write-Host 'End to end OK' -ForegroundColor Green
}
finally {
    if ($AppHost -and -not $AppHost.HasExited) {
        # Aspire's orchestrator (dcp) watches the AppHost: when it ends, it stops what it started.
        Stop-Process -Id $AppHost.Id -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 10
    }
    if ($AppHost) { Remove-E2eContainers $runtime }
    $Http.Dispose()
    Remove-Item $Work -Recurse -Force -ErrorAction SilentlyContinue
}
