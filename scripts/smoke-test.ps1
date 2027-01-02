# End-to-end check for Windows (PowerShell 5.1 or 7+): build + test + pack Stratum, generate services
# that consume the local Stratum.* packages, build them with warnings-as-errors, run one and hit its
# endpoints, check "stratum upgrade", then build and test the full variants.
#
# Usage (from the repo root):
#   powershell -ExecutionPolicy Bypass -File scripts\smoke-test.ps1
#   pwsh -File scripts/smoke-test.ps1
#   -SkipE2e  skips running a system for real at the end (scripts\e2e-test.ps1, needs Docker; a few minutes)
#   -CloseRunning closes the Studio or MCP server that is running from this repository (they lock what is built here)
#   -KeepWork keeps the generated services (the temporary folder is printed at the end) to look into a failure
# When a dotnet command fails, its output is saved in %TEMP%\stratum-smoke-failure.log and its errors are shown.
param([switch]$SkipE2e, [switch]$KeepWork, [switch]$CloseRunning)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8   # dotnet prints UTF-8; avoids garbled accents
Add-Type -AssemblyName System.Net.Http

$Root   = Split-Path -Parent $PSScriptRoot
$Work   = Join-Path ([IO.Path]::GetTempPath()) ("msg-smoke-" + [guid]::NewGuid().ToString('N'))
$StratumDll = Join-Path $Root 'src\Stratum.Cli\bin\Release\net10.0\stratum.dll'
$Pkgs   = Join-Path $Work 'packages'
$Port   = 5987
$Base   = "http://127.0.0.1:$Port"
$App    = $null
$studio = $null
$badApp = $null
$Http   = New-Object System.Net.Http.HttpClient
$Http.Timeout = [TimeSpan]::FromSeconds(5)
New-Item -ItemType Directory -Path $Work | Out-Null

function Pass([string]$msg) { Write-Host "  [OK]   $msg" -ForegroundColor Green }
function Fail([string]$msg) {
    Write-Host "  [FAIL] $msg" -ForegroundColor Red
    $log = Join-Path $Work 'app.out.log'
    if (Test-Path $log) { Get-Content $log -Tail 20 | Out-String -Width 400 | Write-Host }
    throw "Smoke test failed: $msg"
}
function Step([string]$msg) { Write-Host "> $msg" -ForegroundColor Cyan }

# Runs dotnet, hides output unless it fails. ErrorAction is relaxed locally because
# Windows PowerShell 5.1 turns any stderr line of a native command into an error.
function Invoke-Dotnet {
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        # "$_" turns stderr ErrorRecords into plain text (no red NativeCommandError noise).
        $out = & dotnet @args 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $eap
    }
    if ($code -ne 0) {
        # Write-Host (not Out-Host): it also reaches a redirected output (smoke-test.ps1 *> smoke.log).
        $log = Join-Path ([IO.Path]::GetTempPath()) 'stratum-smoke-failure.log'
        Set-Content -Path $log -Value $out -Encoding UTF8
        $errors = @($out | Where-Object { $_ -match ' error [A-Z]+[0-9]+' } | Select-Object -Unique)
        foreach ($line in $(if ($errors.Count -gt 0) { $errors | Select-Object -First 30 } else { $out | Select-Object -Last 40 })) { Write-Host $line }
        Write-Host "  (all the output: $log)"
        Fail "dotnet $($args -join ' ') (exit $code)"
    }
}

# Runs dotnet and returns its output as text (for commands whose output is checked). Exit code in $LASTEXITCODE.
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

function Get-Http([string]$path, [string]$correlationId) {
    $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, "$Base$path")
    if ($correlationId) { [void]$req.Headers.TryAddWithoutValidation('X-Correlation-ID', $correlationId) }
    $res = $Http.SendAsync($req).GetAwaiter().GetResult()
    $correlation = $null
    $values = $null
    if ($res.Headers.TryGetValues('X-Correlation-ID', [ref]$values)) { $correlation = @($values)[0] }
    [pscustomobject]@{
        Status        = [int]$res.StatusCode
        ContentType   = if ($res.Content.Headers.ContentType) { $res.Content.Headers.ContentType.MediaType } else { $null }
        CorrelationId = $correlation
        Body          = $res.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    }
}

# What is running from this repository's bin\Release: Windows doesn't let the build write over it (MSB3027).
function Get-RunningFromHere {
    if ($env:OS -ne 'Windows_NT') { return @() }
    @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='stratum.exe'" | Where-Object {
        $line = "$($_.ExecutablePath) $($_.CommandLine)".Replace('/', '\')
        $here = $line.IndexOf("$Root\src\Stratum.Cli\bin\Release\", [StringComparison]::OrdinalIgnoreCase) -ge 0
        $relative = $line -match '(^|[\s"])(\.\\)?(src\\Stratum\.Cli\\)?bin\\Release\\net[\d.]+\\stratum\.'
        $_.ProcessId -ne $PID -and ($here -or $relative)
    })
}

try {
    $running = @(Get-RunningFromHere)
    if ($running.Count -gt 0) {
        foreach ($p in $running) {
            $what = if ($p.CommandLine -match '\bmcp\b') { 'MCP server (your AI assistant opened it: Claude Code, Copilot...)' } elseif ($p.CommandLine -match '\bstudio\b') { 'Studio' } else { 'Stratum' }
            Write-Host "  - $($p.ProcessId)  $what`n      $($p.CommandLine)" -ForegroundColor Yellow
        }
        if (-not $CloseRunning) {
            $ids = @($running | ForEach-Object ProcessId) -join ','
            Fail "Stratum is running from this repository and locks what has to be built. Close it (Ctrl+C in its window; the MCP server, closing the assistant), run 'Stop-Process -Id $ids', or repeat with -CloseRunning"
        }
        $running | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
        Start-Sleep -Seconds 1
        if (@(Get-RunningFromHere).Count -gt 0) { Fail 'Stratum is still running: whoever opened it opens it again (close the assistant)' }
        Pass 'closed what was running from this repository'
    }

    Step 'Build, test and pack Stratum'
    $sln = Join-Path $Root 'Stratum.slnx'
    Invoke-Dotnet build $sln -c Release -v q -nologo
    Invoke-Dotnet test  $sln -c Release --no-build -v q -nologo;              Pass 'Stratum.ServiceDefaults.* and Stratum.Messaging tests pass'
    Invoke-Dotnet pack  $sln -c Release --no-build -o $Pkgs -v q -nologo
    Pass ("packed: " + ((Get-ChildItem $Pkgs -Filter *.nupkg | ForEach-Object Name) -join ' '))
    $Version = (& dotnet $StratumDll --version | Out-String).Trim()
    $helpMain = (& dotnet $StratumDll --help 2>&1 | Out-String)
    $helpNew = (& dotnet $StratumDll new --help 2>&1 | Out-String)
    if ($helpMain -like '*stratum new*' -and $helpNew -like '*stratum new*' -and $helpMain -notlike '*Exception*') { Pass 'stratum --help and stratum new --help' } else { Fail "--help: $helpMain" }
    $env:STRATUM_NO_UPDATE_CHECK = '1'
    $updateOut = (Get-DotnetOutput $StratumDll update) -join "`n"
    Remove-Item Env:STRATUM_NO_UPDATE_CHECK
    if ($updateOut.Contains('No se pudo consultar nuget.org') -and $helpMain -like '*stratum update*') { Pass 'stratum update: without nuget.org (or turned off) it says so and goes on' } else { Fail "stratum update: $updateOut" }

    # The global NuGet cache keeps packages by id+version: drop this version, so we test the one just packed. Only this one:
    # the services on this machine may use the others (without them, NETSDK1064 until the next restore).
    $globalLine = (& dotnet nuget locals global-packages --list | Out-String).Trim()
    $global = $globalLine.Substring($globalLine.IndexOf(':') + 1).Trim()
    Get-ChildItem $global -Directory -Filter 'stratumkit.*' -ErrorAction SilentlyContinue |
        ForEach-Object { Join-Path $_.FullName $Version } | Where-Object { Test-Path $_ } |
        Remove-Item -Recurse -Force

    Step "Generate every feature combination worth checking (Stratum $Version)"
    Invoke-Dotnet $StratumDll new Orders  -o (Join-Path $Work 'full') --package-source $Pkgs;          Pass 'full (default features)'
    Invoke-Dotnet $StratumDll new Billing -o (Join-Path $Work 'auth') --package-source $Pkgs --auth;   Pass 'full + auth'
    Invoke-Dotnet $StratumDll new Catalog -o (Join-Path $Work 'core') --package-source $Pkgs `
        --no-observability --no-openapi --no-resilience --no-tests;                                Pass 'core (framework only)'
    Invoke-Dotnet $StratumDll new --from (Join-Path $Work 'auth\stratum.json') -o (Join-Path $Work 'from') --package-source $Pkgs
    Pass '--from stratum.json'

    Step 'Template sanity'
    $files = 'full', 'auth', 'core', 'from' | ForEach-Object { Get-ChildItem -Path (Join-Path $Work $_) -Recurse -File }
    $leftovers = $files | Select-String -Pattern '@stratum:|\{\{Service\}\}|\{\{service-kebab\}\}|\{\{DevPort\}\}|\{\{StratumVersion\}\}|__Service__'
    if ($leftovers) { $leftovers | Out-String -Width 400 | Write-Host; Fail 'unrendered template markers found' }
    Pass 'no template markers left'

    foreach ($f in ($files | Where-Object Extension -eq '.json')) {
        try { Get-Content $f.FullName -Raw | ConvertFrom-Json | Out-Null } catch { Fail "invalid JSON: $($f.FullName)" }
    }
    Pass 'all JSON files are valid'

    $hashes = {
        param($dir)
        $prefix = (Get-Item $dir).FullName   # same path format Get-ChildItem returns (8.3 names, etc.)
        Get-ChildItem $dir -Recurse -File | ForEach-Object {
            $_.FullName.Substring($prefix.Length) + '|' + (Get-FileHash $_.FullName -Algorithm SHA256).Hash
        } | Sort-Object
    }
    $diff = Compare-Object (& $hashes (Join-Path $Work 'auth')) (& $hashes (Join-Path $Work 'from'))
    if ($diff) { $diff | Out-String -Width 400 | Write-Host; Fail '--from differs' }
    Pass '--from reproduces the same service'

    $props = Get-Content (Join-Path $Work 'core\Directory.Packages.props') -Raw
    if ($props -like "*Include=""StratumKit.ServiceDefaults"" Version=""$Version""*") { Pass "service pins Stratum.ServiceDefaults $Version" } else { Fail 'Stratum.ServiceDefaults version' }

    Step "Build 'core' service (TreatWarningsAsErrors)"
    Invoke-Dotnet build (Join-Path $Work 'core') -c Release -v q -nologo
    Pass 'core builds against the local Stratum.ServiceDefaults package with zero warnings'

    Step "Run 'core' service and test the contract"
    # Content root = working directory, where appsettings.json is copied.
    $appDir = Join-Path $Work 'core\src\Catalog.Api\bin\Release\net10.0'
    $env:ASPNETCORE_URLS = $Base
    $env:ASPNETCORE_ENVIRONMENT = 'Production'
    $App = Start-Process dotnet -ArgumentList 'Catalog.Api.dll' -WorkingDirectory $appDir -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $Work 'app.out.log') -RedirectStandardError (Join-Path $Work 'app.err.log')
    Remove-Item Env:ASPNETCORE_URLS, Env:ASPNETCORE_ENVIRONMENT

    $up = $false
    for ($i = 0; $i -lt 50 -and -not $up; $i++) {
        try { $up = (Get-Http '/health/live').Status -eq 200 } catch { Start-Sleep -Milliseconds 200 }
    }
    if (-not $up) { Fail 'service did not start' }

    if ((Get-Http '/health/live').Status  -eq 200) { Pass '/health/live 200' }  else { Fail '/health/live' }
    if ((Get-Http '/health/ready').Status -eq 200) { Pass '/health/ready 200' } else { Fail '/health/ready' }

    $ping = Get-Http '/api/v1/ping'
    if ($ping.Body -like '*"service":"catalog"*') { Pass "/api/v1/ping -> $($ping.Body)" } else { Fail "ping: $($ping.Body)" }

    $nf = Get-Http '/nope' 'smoke-42'
    if ($nf.Status -eq 404 -and $nf.ContentType -eq 'application/problem+json') { Pass '404 is application/problem+json' } else { Fail "404: $($nf.Status) $($nf.ContentType)" }
    if ($nf.CorrelationId -eq 'smoke-42') { Pass 'X-Correlation-ID echoed' } else { Fail "correlation header: $($nf.CorrelationId)" }
    if ($nf.Body -like '*"correlationId":"smoke-42"*') { Pass 'ProblemDetails has correlationId' } else { Fail "problem body: $($nf.Body)" }

    $bad = Get-Http '/health/live' '<script>'
    if ($bad.CorrelationId -ne '<script>') { Pass 'unsafe correlation id rejected' } else { Fail 'unsafe correlation id accepted' }

    Stop-Process -Id $App.Id -Force; $App.WaitForExit(); $App = $null
    $firstLine = Get-Content (Join-Path $Work 'app.out.log') -TotalCount 1
    if ($firstLine -and $firstLine.TrimStart().StartsWith('{')) { Pass 'logs are structured JSON in Production' } else { Fail "logs not JSON: $firstLine" }

    Step 'Startup fails fast on invalid configuration'
    $env:Service__Version = 'banana'
    $badApp = Start-Process dotnet -ArgumentList 'Catalog.Api.dll', '--urls', "http://127.0.0.1:$($Port + 1)" `
        -WorkingDirectory $appDir -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $Work 'bad.out.log') -RedirectStandardError (Join-Path $Work 'bad.err.log')
    Remove-Item Env:Service__Version
    $null = $badApp.Handle   # PowerShell 5.1 needs this to read ExitCode later
    # It ends with an unhandled exception: Windows (error reporting, the antivirus) can take a while to let it go.
    # What fails the test at once is that it answers; that it's slow to close, only after a minute, and saying so.
    $badAnswers = $false
    $badLimit = (Get-Date).AddSeconds(60)
    while (-not $badApp.WaitForExit(500) -and -not $badAnswers -and (Get-Date) -lt $badLimit) {
        try { $null = $Http.GetAsync("http://127.0.0.1:$($Port + 1)/health/live").GetAwaiter().GetResult(); $badAnswers = $true } catch { }
    }
    $badClosed = $badApp.HasExited
    if (-not $badClosed) { Stop-Process -Id $badApp.Id -Force -ErrorAction SilentlyContinue; $null = $badApp.WaitForExit(10000) }
    $badLog = (Get-Content (Join-Path $Work 'bad.out.log') -Raw) + (Get-Content (Join-Path $Work 'bad.err.log') -Raw)
    if ($badClosed -and $badApp.ExitCode -ne 0 -and $badLog -like '*SemVer*') {
        Pass 'invalid Service:Version stops startup with a clear message'
    } else {
        Write-Host "  --- log of the service with the invalid configuration (port $($Port + 1)) ---"
        Write-Host $badLog
        Remove-Item (Join-Path $Work 'app.out.log') -ErrorAction SilentlyContinue   # the good service's log says nothing here
        if ($badAnswers) { Fail 'service started with invalid config' }
        elseif (-not $badClosed) { Fail 'the service with invalid config did not close in 60 s (it never answered)' }
        else { Fail "no validation message (exit code $($badApp.ExitCode))" }
    }

    Step 'stratum upgrade'
    $upgraded = Join-Path $Work 'upgraded'
    Copy-Item (Join-Path $Work 'core') $upgraded -Recurse
    Invoke-Dotnet $StratumDll upgrade --path $upgraded --to 9.9.9
    $upProps = Get-Content (Join-Path $upgraded 'Directory.Packages.props') -Raw
    $upJson  = Get-Content (Join-Path $upgraded 'stratum.json') -Raw
    if ($upProps -like '*Include="StratumKit.ServiceDefaults" Version="9.9.9"*' -and $upJson -like '*"stratumVersion": "9.9.9"*') {
        Pass 'upgrade bumps Stratum.* packages and stratum.json'
    } else { Fail 'upgrade' }
    Invoke-Dotnet $StratumDll enum add Tier --values "Basic, Gold" --path $upgraded
    $alignedProps = Get-Content (Join-Path $upgraded 'Directory.Packages.props') -Raw
    if ($alignedProps -like "*Include=""StratumKit.ServiceDefaults"" Version=""$Version""*" -and $alignedProps -notlike '*Version="9.9.9"*') {
        Pass "a change made with this Stratum puts every Stratum.* package at $Version"
    } else { Fail 'packages not aligned' }

    Step 'stratum add entity'
    $full = Join-Path $Work 'full'
    Invoke-Dotnet $StratumDll add entity Product  --path $full --props 'Name:string, Price:decimal, Description:string?, Stock:int'
    Invoke-Dotnet $StratumDll add entity Category --path $full --props 'Title:string, Position:int?' --plural Categories
    Invoke-Dotnet $StratumDll add entity Invoice  --path (Join-Path $Work 'auth') --db sqlserver --props 'Number:string, Total:decimal, Paid:bool'
    Pass 'entities added (postgres + sqlserver)'

    $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    & dotnet $StratumDll add entity Product --path $full --props 'Name:string' 2>&1 | Out-Null
    $dupCode = $LASTEXITCODE; $ErrorActionPreference = $eap
    if ($dupCode -ne 0) { Pass 'duplicate entity rejected' } else { Fail 'duplicate entity accepted' }

    $reg = Get-Content (Join-Path $full 'src\Orders.Api\Features\FeatureRegistration.g.cs') -Raw
    $pkg = Get-Content (Join-Path $full 'Directory.Packages.props') -Raw
    $dev = Get-Content (Join-Path $full 'src\Orders.Api\appsettings.Development.json') -Raw
    if ($reg -like '*MapProductEndpoints*' -and $pkg -like '*Npgsql.EntityFrameworkCore.PostgreSQL*' -and $dev -like '*"Database"*') {
        Pass 'registration, packages and connection string wired'
    } else { Fail 'entity wiring' }

    Invoke-Dotnet $StratumDll new --from (Join-Path $full 'stratum.json') -o (Join-Path $Work 'regen') --package-source $Pkgs
    Pass 'stratum new --from regenerates the entities'

    Step 'Clean Architecture + DDD'
    $clean = Join-Path $Work 'clean'
    Invoke-Dotnet $StratumDll new Catalog -o $clean --architecture clean-ddd --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Product  --path $clean --props 'Name:string, Price:decimal, Description:string?'
    Invoke-Dotnet $StratumDll add entity Category --path $clean --props 'Title:string, Position:int?' --plural Categories
    foreach ($p in 'Domain', 'Application', 'Infrastructure', 'Api') {
        if (-not (Test-Path (Join-Path $clean "src\Catalog.$p\Catalog.$p.csproj"))) { Fail "missing Catalog.$p" }
    }
    $agg  = Get-Content (Join-Path $clean 'src\Catalog.Domain\Products\Product.g.cs') -Raw
    $cmd  = Get-Content (Join-Path $clean 'src\Catalog.Application\Products\ProductCommands.g.cs') -Raw
    $repo = Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\RepositoryRegistration.g.cs') -Raw
    if ($agg -like '*AggregateRoot<Guid>*' -and $cmd -like '*ICommandHandler<CreateProduct, Guid>*' -and $repo -like '*AddScoped<IProductRepository, ProductRepository>*') {
        Pass 'Domain / Application / Infrastructure / Api with aggregates, use cases and repositories'
    } else { Fail 'clean-ddd structure' }
    $cleanLeft = Get-ChildItem $clean -Recurse -File | Select-String -Pattern '@stratum:|\{\{Service\}\}|\{\{Entity\}\}|__Entity__'
    if ($cleanLeft) { $cleanLeft | Out-String -Width 400 | Write-Host; Fail 'unrendered markers in clean-ddd' }
    Pass 'no template markers left in clean-ddd'
    # Names the compiler would confuse (0.54): a class called like the service (its root namespace) or like a .NET type.
    $clashOut = Get-DotnetOutput $StratumDll add entity Catalog --path $clean --props 'Name:string'
    $clashService = ($LASTEXITCODE -ne 0) -and $clashOut.Contains('igual que el servicio')
    $null = Get-DotnetOutput $StratumDll add entity Task --path $clean --props 'Name:string'
    $clashTask = $LASTEXITCODE -ne 0
    $null = Get-DotnetOutput $StratumDll enum add Type --values 'A, B' --path $clean
    $clashType = $LASTEXITCODE -ne 0
    $null = Get-DotnetOutput $StratumDll new Guid -o (Join-Path $Work 'guid')
    $clashGuid = ($LASTEXITCODE -ne 0) -and -not (Test-Path (Join-Path $Work 'guid'))
    $queries = Get-Content (Join-Path $clean 'src\Catalog.Application\Products\ProductQueries.g.cs') -Raw
    $dbSets = Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\CatalogDbContext.g.cs') -Raw
    if ($clashService -and $clashTask -and $clashType -and $clashGuid -and $queries.Contains('using Product = global::Catalog.Domain.Products.Product;') `
        -and $dbSets.Contains('DbSet<global::Catalog.Domain.Products.Product> Products')) {
        Pass "class names the compiler would confuse are refused (the service's namespace, Task, Type, Guid); the entity by its full name outside its folder"
    } else { Fail "name clashes: $clashOut" }

    Step 'Editable entities (stratum entity)'
    $cp = Join-Path $clean 'src\Catalog.Domain\Products\Product.cs'
    $gp = Join-Path $clean 'src\Catalog.Domain\Products\Product.g.cs'
    # User code in the partial class: must survive every regeneration.
    $userCode = @'
using Stratum.Ddd;

namespace Catalog.Domain.Products;

public sealed partial class Product
{
    partial void EnsureInvariants()
    {
        if (Price < 0)
        {
            throw new DomainException("Price can't be negative.");
        }
    }

    public string Label => $"{Name} ({Price})";
}
'@
    Set-Content -Path $cp -Value $userCode -Encoding UTF8
    $out = Get-DotnetOutput $StratumDll entity update Product --path $clean --props 'Title:string, Price:decimal, Stock:int' --rename Name=Title
    if ($LASTEXITCODE -ne 0) { $out | Out-String -Width 400 | Write-Host; Fail 'entity update' }
    if ($out -like '*Product.Name se renombra a Title*' -and $out -like '*Product.Description se elimina*') {
        Pass 'update warns about renamed/removed properties used in user code'
    } else { $out | Out-String -Width 400 | Write-Host; Fail 'entity update warnings' }
    $g = Get-Content $gp -Raw
    if ((Get-Content $cp -Raw) -like '*Label => *' -and $g -like '*public string Title*' -and $g -notlike '*Description*') {
        Pass 'properties regenerated in .g.cs, user partial untouched'
    } else { Fail 'entity update' }
    if ((Get-Content (Join-Path $clean 'stratum.json') -Raw) -like '*"from": "Name"*') { Pass 'rename recorded in stratum.json (pendingRenames)' } else { Fail 'pendingRenames' }
    Set-Content -Path $cp -Value ($userCode.Replace('{Name} ({Price})', '{Title} ({Price})')) -Encoding UTF8
    $out = Get-DotnetOutput $StratumDll entity update Product --path $clean --props 'Title:string, Price:decimal, Stock:int'
    if ($out -like '*Nada que cambiar*') { Pass 'no-op update changes nothing' } else { $out | Out-String -Width 400 | Write-Host; Fail 'no-op update' }
    Invoke-Dotnet $StratumDll add entity Tag --path $clean --props 'Label:string'
    Invoke-Dotnet $StratumDll entity remove Tag --path $clean --delete-own-files
    if (Get-ChildItem $clean -Recurse -File -Filter 'Tag*.cs') { Fail 'entity remove left files' }

    # References between entities and aggregate operations (built and tested below with the full services).
    Invoke-Dotnet $StratumDll add entity Review --path $clean --props 'Text:string, Product:Product, ReplyToId:Review?'
    Invoke-Dotnet $StratumDll entity operation add Product Discontinue --params 'Reason:string' --path $clean
    Invoke-Dotnet $StratumDll entity operation add Product Restock --path $clean
    $cr = Join-Path $clean 'src'
    $refOk = (Get-Content (Join-Path $cr 'Catalog.Infrastructure\Persistence\Reviews\ReviewConfiguration.g.cs') -Raw) -like '*HasOne<global::Catalog.Domain.Products.Product>().WithMany().HasForeignKey(e => e.ProductId)*' `
        -and (Get-Content (Join-Path $cr 'Catalog.Application\Reviews\ReviewCommands.g.cs') -Raw) -like '*MissingReferenceAsync*' `
        -and (Get-Content (Join-Path $cr 'Catalog.Infrastructure\Persistence\Products\ProductIntegrity.g.cs') -Raw) -like '*InUseAsync*' `
        -and (Get-Content (Join-Path $cr 'Catalog.Domain\Products\Product.Discontinue.cs') -Raw) -like '*public partial void Discontinue(string reason)*' `
        -and (Get-Content (Join-Path $cr 'Catalog.Api\Features\Products\ProductOperationEndpoints.g.cs') -Raw) -like '*"/{id:guid}/discontinue"*' `
        -and (Get-Content (Join-Path $cr 'Catalog.Domain\Products\ProductOperations.g.cs') -Raw) -like '*record ProductRestocked(Guid ProductId)*'
    $null = Get-DotnetOutput $StratumDll entity remove Product --path $clean   # expected to fail: checked through $LASTEXITCODE
    if ($refOk -and $LASTEXITCODE -ne 0) { Pass 'clean-ddd: references (foreign keys, checks) and aggregate operations' } else { Fail 'clean-ddd references/operations' }
    # Specification and user stories (on a copy: docs/ doesn't change how the service builds).
    $cleanDocs = Join-Path $Work 'clean-docs'
    Copy-Item $clean $cleanDocs -Recurse
    $docs = Join-Path $cleanDocs 'docs'
    Invoke-Dotnet $StratumDll spec --path $cleanDocs
    $story = Get-ChildItem (Join-Path $docs 'historias') -Filter 'CAT-*-product-discontinue.md' -ErrorAction SilentlyContinue | Select-Object -First 1
    $again = Get-DotnetOutput $StratumDll spec --path $cleanDocs
    if ((Test-Path (Join-Path $docs 'especificacion.g.md')) -and (Test-Path (Join-Path $docs 'contexto.md')) -and $story `
        -and (Get-Content (Join-Path $docs 'especificacion.g.md') -Raw) -like '*/api/v1/products/{id}/discontinue*' `
        -and (Get-Content $story.FullName -Raw) -like '*Discontinue de Product*' -and ($again -join "`n") -like '*al d*a*') {
        Pass 'spec: especificacion, contexto e historias con criterios en Gherkin'
    } else { Fail 'spec' }
    Add-Content $story.FullName 'mine'
    Invoke-Dotnet $StratumDll entity operation add Product Archive --path $cleanDocs
    $archived = Get-ChildItem (Join-Path $docs 'historias') -Filter 'CAT-*-product-archive.md' -ErrorAction SilentlyContinue
    if ((Get-Content (Join-Path $docs 'especificacion.g.md') -Raw) -like '*/api/v1/products/{id}/archive*' -and $archived `
        -and (Get-Content $story.FullName -Raw) -like '*mine*') {
        Pass 'spec: a model change updates the specification and adds the new story (the user''s stay)'
    } else { Fail 'spec not kept up to date' }
    # Stories, spec-driven (0.85): a story of yours with its scenarios, rules and the model it needs; its plan; its tasks
    # (the generated story of an operation: its rule file, done when it's no longer the skeleton); a test per scenario.
    $newStory = Get-DotnetOutput $StratumDll story new 'Precio nunca negativo' --as gestor --want 'que ningun producto tenga precio negativo' --so 'no vender a perdidas' --path $cleanDocs
    $storyRel = ((($newStory -join "`n") -split "`n") | Where-Object { $_ -match '^\S+ (docs/historias/\S+\.md)$' } | Select-Object -First 1) -replace '^\S+ ', ''
    $storyFile = Join-Path $cleanDocs $storyRel
    $storyId = ((Split-Path $storyFile -Leaf) -split '-')[0..1] -join '-'
    $storyText = [System.IO.File]::ReadAllText($storyFile).Replace("`r`n", "`n")
    $storyText = $storyText.Replace("  Escenario: _(por completar)_`n    Dado " + [char]0x2026 + "`n    Cuando " + [char]0x2026 + "`n    Entonces " + [char]0x2026, "  Escenario: Precio negativo`n    Cuando creo un producto con precio -1`n    Entonces la respuesta es 400")
    $storyText = $storyText.Replace("- [ ] _(por completar: cada regla, con su escenario arriba)_", "- [x] El precio es 0 o mas")
    $storyText = $storyText.Replace('# stratum entity update Booking --props "' + [char]0x2026 + '"' + "`n", "stratum rule set Product.Price --min 0`n")
    [System.IO.File]::WriteAllText($storyFile, $storyText)
    $storyTests = Join-Path $cleanDocs 'tests\Catalog.Api.Tests\Stories'
    New-Item -ItemType Directory -Path $storyTests -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $storyTests 'PriceTests.cs'), "namespace Catalog.Api.Tests.Stories;`npublic sealed class PriceTests`n{`n    [Fact]`n    [Trait(`"Escenario`", `"$storyId " + [char]0x00B7 + " Precio negativo`")]`n    public void NegativePriceIsRejected() { }`n}`n")
    $show = (Get-DotnetOutput $StratumDll story show $storyId --path $cleanDocs) -join "`n"
    $plan = (Get-DotnetOutput $StratumDll story plan $storyId --path $cleanDocs) -join "`n"
    Invoke-Dotnet $StratumDll story plan $storyId --apply --path $cleanDocs
    $planned = (Get-DotnetOutput $StratumDll story plan $storyId --path $cleanDocs) -join "`n"
    $discId = (($story.Name) -split '-')[0..1] -join '-'
    $discBefore = (Get-DotnetOutput $StratumDll story show $discId --path $cleanDocs) -join "`n"
    $rule = Join-Path $cleanDocs 'src\Catalog.Domain\Products\Product.Discontinue.cs'
    [System.IO.File]::WriteAllText($rule, ([regex]'// 1\. Check the rule;[^\n]*').Replace([System.IO.File]::ReadAllText($rule), 'if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Falta el motivo.");', 1))
    $discAfter = (Get-DotnetOutput $StratumDll story show $discId --path $cleanDocs) -join "`n"
    $list = (Get-DotnetOutput $StratumDll story list --path $cleanDocs) -join "`n"
    $null = Get-DotnetOutput $StratumDll story status $storyId verificada --path $cleanDocs   # expected to fail
    $verifyCode = $LASTEXITCODE
    if ($show -like '*Como gestor quiero que ningun producto tenga precio negativo*' -and $show -like '*Precio negativo  (test PriceTests.NegativePriceIsRejected)*' `
        -and $plan -like '*+ stratum rule set Product.Price --min 0*' -and $planned -like '*stratum rule set Product.Price --min 0*' -and $planned -notlike '*+ stratum rule set*' `
        -and ([System.IO.File]::ReadAllText($storyFile)) -match '(?m)^\*\*Estado:\*\* planificada' `
        -and $discBefore -like '*La regla de Product Discontinue*' -and $discAfter -notlike ('*' + [char]0x25CB + ' La regla de Product Discontinue*') `
        -and $list -like '*PLANIFICADA (1)*' -and $verifyCode -ne 0) {
        Pass 'story: a story of yours (scenarios, rules, model), its plan applied, its tasks and the test of each scenario'
    } else { $show; $plan; $planned; $discAfter; $list; Fail 'story' }
    # Changes, spec-driven like OpenSpec (0.86): a change with its requirement and scenario, its design (a model command
    # under its service), the task the design adds when applied, the coherence check and the archive to the living spec.
    $dot = [char]0x00B7
    $newChange = (Get-DotnetOutput $StratumDll change new 'Destacar productos' --services Catalog --why 'Vender mas lo que interesa.' --path $cleanDocs) -join "`n"
    $changeRel = [regex]::Match($newChange, '(docs/cambios/[^/\s]+)/').Groups[1].Value
    $changeDir = Join-Path $cleanDocs $changeRel
    $changeId = ((Split-Path $changeDir -Leaf) -split '-')[0..1] -join '-'
    $null = Get-DotnetOutput $StratumDll change analyze $changeId --path $cleanDocs   # a draft: warnings, exit 1
    $draftCode = $LASTEXITCODE
    $proposal = Join-Path $changeDir 'propuesta.md'
    [System.IO.File]::WriteAllText($proposal, [System.IO.File]::ReadAllText($proposal).Replace('- _(por completar)_', '- Una operacion para destacar un producto.'))
    $reqFile = Join-Path $changeDir 'requisitos.md'
    $reqText = [System.IO.File]::ReadAllText($reqFile).Replace("`r`n", "`n")
    $reqText = $reqText.Substring(0, $reqText.IndexOf("`n## R1") + 1) + "## R1 $dot Destacar un producto`n`n**Servicio:** Catalog`n`nCUANDO el gestor destaca un producto, EL SISTEMA DEBE marcarlo como destacado.`n`n``````gherkin`nEscenario: Destacar un producto`n  Cuando destaco un producto`n  Entonces sale destacado`n```````n"
    [System.IO.File]::WriteAllText($reqFile, $reqText)
    $designFile = Join-Path $changeDir 'diseno.md'
    [System.IO.File]::WriteAllText($designFile, "# Dise" + [char]0x00F1 + "o`n`n## Modelo`n`n### Catalog`n`n``````bash`nstratum entity operation add Product Promote`n```````n")
    $tasksFile = Join-Path $changeDir 'tareas.md'
    [System.IO.File]::WriteAllText($tasksFile, [System.IO.File]::ReadAllText($tasksFile).Replace('- [ ] ' + [char]0x2026, "- [ ] R1 $dot Mostrar los destacados primero"))
    $changeTests = Join-Path $cleanDocs 'tests\Catalog.Api.Tests\Changes'
    New-Item -ItemType Directory -Path $changeTests -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $changeTests 'PromoteTests.cs'), "namespace Catalog.Api.Tests.Changes;`npublic sealed class PromoteTests`n{`n    [Fact]`n    [Trait(`"Escenario`", `"$changeId $dot Destacar un producto`")]`n    public void PromoteMarksIt() { }`n}`n")
    $cPlan = (Get-DotnetOutput $StratumDll change plan $changeId --path $cleanDocs) -join "`n"
    $cApply = (Get-DotnetOutput $StratumDll change plan $changeId --apply --path $cleanDocs) -join "`n"
    Invoke-Dotnet $StratumDll change task $changeId "R1 $dot Mostrar los destacados primero" --path $cleanDocs
    $promote = Join-Path $cleanDocs 'src\Catalog.Domain\Products\Product.Promote.cs'
    [System.IO.File]::WriteAllText($promote, ([regex]'// 1\. Check the rule;[^\n]*').Replace([System.IO.File]::ReadAllText($promote), 'if (Title.Length == 0) throw new DomainException("Sin titulo.");', 1))
    $cShow = (Get-DotnetOutput $StratumDll change show $changeId --path $cleanDocs) -join "`n"
    $cAnalyze = (Get-DotnetOutput $StratumDll change analyze $changeId --path $cleanDocs) -join "`n"
    $planTasks = ([regex]::Matches([System.IO.File]::ReadAllText($tasksFile), 'Product\.Promote\.cs')).Count
    $null = Get-DotnetOutput $StratumDll change archive $changeId --path $cleanDocs   # not verified: refused
    $archiveCode = $LASTEXITCODE
    Invoke-Dotnet $StratumDll change archive $changeId --force --path $cleanDocs
    $cList = (Get-DotnetOutput $StratumDll change list --all --path $cleanDocs) -join "`n"
    $living = Join-Path $cleanDocs 'docs\specs\Catalog.md'
    if ($draftCode -ne 0 -and $cPlan -like '*+ stratum entity operation add Product Promote*' -and $cApply -like '*1 tarea(s) nueva(s)*' `
        -and $planTasks -eq 1 -and $cShow -like '*Tareas: 2 de 2 hechas*' -and $cShow -like '*Destacar un producto  (PromoteTests.PromoteMarksIt)*' `
        -and $cAnalyze -like '*coherente*' -and $cAnalyze -notlike '*aviso(s)*' -and $archiveCode -ne 0 `
        -and (Test-Path $living) -and ([System.IO.File]::ReadAllText($living)) -match '(?m)^## Destacar un producto' `
        -and -not (Test-Path $changeDir) -and $cList -like '*ARCHIVADOS (1)*') {
        Pass 'change: proposal, requirement with its scenario and test, design applied (its task added), coherent, archived to the living spec'
    } else { $newChange; $cPlan; $cApply; $cShow; $cAnalyze; $cList; Fail 'change' }
    # 0.87: a service's command under ### sistema and a heading with spaces in front are pointed out; archiving an
    # unverified change says what it still needs.
    $null = Get-DotnetOutput $StratumDll change new 'Cambio a medias' --services Catalog --path $cleanDocs
    $halfDir = (Get-ChildItem (Join-Path $cleanDocs 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-*-cambio-a-medias' } | Select-Object -First 1).FullName
    $halfId = ((Split-Path $halfDir -Leaf) -split '-')[0..1] -join '-'
    $dot = [char]0x00B7
    [System.IO.File]::WriteAllText((Join-Path $halfDir 'diseno.md'), "# Dise" + [char]0x00F1 + "o $dot $halfId`n`n  ## Modelo`n`n### sistema`n`n``````bash`nstratum add entity Tag --props `"Name:string`"`n```````n")
    $halfAnalyze = (Get-DotnetOutput $StratumDll change analyze $halfId --path $cleanDocs) -join "`n"
    $halfArchive = (Get-DotnetOutput $StratumDll change archive $halfId --path $cleanDocs) -join "`n"
    if ($halfAnalyze -like '*bajo ### sistema*' -and $halfAnalyze -like '*con espacios delante*' -and $halfArchive -like '*Le falta:*' -and $halfArchive -like '*hueco(s)*') {
        Pass "change: a service command under ### sistema and indented headings are pointed out; archive says what's missing"
    } else { $halfAnalyze; $halfArchive; Fail 'change coherence (0.87)' }
    # 0.88: the plan is simulated in order on a copy (a command that needs an earlier one isn't a failure, and the
    # system doesn't change), a service's block can come back further down, and applying twice changes nothing.
    $null = Get-DotnetOutput $StratumDll change new 'Paquetes' --services Catalog --path $cleanDocs
    $packDir = (Get-ChildItem (Join-Path $cleanDocs 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-*-paquetes' } | Select-Object -First 1).FullName
    $packId = ((Split-Path $packDir -Leaf) -split '-')[0..1] -join '-'
    $fence = '``' + '`'
    $packDesign = "# Dise" + [char]0x00F1 + "o $dot $packId`n`n## Modelo`n`n### Catalog`n`n$fence" + "bash`nstratum valueobject add Weight --props `"Grams:int`"`n$fence`n`n### Catalog`n`n$fence" + "bash`nstratum add entity Parcel --props `"Code:string, Weight:Weight`"`n$fence`n"
    [System.IO.File]::WriteAllText((Join-Path $packDir 'diseno.md'), $packDesign)
    Push-Location ([System.IO.Path]::GetTempPath())
    try { $packPlan = (Get-DotnetOutput $StratumDll change plan $packId --path $cleanDocs) -join "`n" } finally { Pop-Location }
    $packUntouched = ([System.IO.File]::ReadAllText((Join-Path $cleanDocs 'stratum.json'))) -notmatch '"Weight"'
    Invoke-Dotnet $StratumDll change plan $packId --apply --path $cleanDocs
    $packAgain = (Get-DotnetOutput $StratumDll change plan $packId --apply --path $cleanDocs) -join "`n"
    $packAgainCode = $LASTEXITCODE
    $packShow = (Get-DotnetOutput $StratumDll change show $packId --path $cleanDocs) -join "`n"   # 0.89: each step in words
    if ($packPlan -notlike ('*' + [char]0x2715 + '*') -and $packPlan -like '*2 cambio(s) por aplicar*' -and $packUntouched `
        -and ([System.IO.File]::ReadAllText((Join-Path $cleanDocs 'stratum.json'))) -match '"Parcel"' -and $packAgainCode -eq 0 -and $packAgain -like '*tiene lo que pide el cambio*' `
        -and $packShow -like ('*1. Valor compuesto Weight: Grams (n' + [char]0x00FA + 'mero)*') -and $packShow -like '*2. Entidad Parcel: Code (texto), Weight (Weight)*') {
        Pass 'change plan: simulated in order on a copy (no false failures, system untouched), repeated blocks in order, applying twice changes nothing'
    } else { $packPlan; $packAgain; Fail 'change plan (0.88)' }
    # 0.90: change mode. The Studio keeps a service's whole model in the change (modelo/<servicio>.json) and the
    # design applies it with "stratum model apply --from"; the system doesn't change until the plan is applied.
    $null = Get-DotnetOutput $StratumDll change new 'Modelo del Studio' --services Catalog --path $cleanDocs
    $modDir = (Get-ChildItem (Join-Path $cleanDocs 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-*-modelo-del-studio' } | Select-Object -First 1).FullName
    $modFolder = Split-Path $modDir -Leaf
    $modId = ($modFolder -split '-')[0..1] -join '-'
    $modEdit = Join-Path $Work 'model-edit'
    if (Test-Path $modEdit) { Remove-Item $modEdit -Recurse -Force }
    Copy-Item $cleanDocs $modEdit -Recurse
    Invoke-Dotnet $StratumDll enum add Color --values 'Red, Green' --path $modEdit
    $null = New-Item -ItemType Directory -Force (Join-Path $modDir 'modelo')
    Copy-Item (Join-Path $modEdit 'stratum.json') (Join-Path $modDir 'modelo\catalog.json')
    $modDesign = "# Dise" + [char]0x00F1 + "o $dot $modId`n`n## Modelo`n`n### Catalog`n`n$fence" + "bash`nstratum model apply --from docs/cambios/$modFolder/modelo/catalog.json`n$fence`n"
    [System.IO.File]::WriteAllText((Join-Path $modDir 'diseno.md'), $modDesign)
    $modShow = (Get-DotnetOutput $StratumDll change show $modId --path $cleanDocs) -join "`n"
    Push-Location ([System.IO.Path]::GetTempPath())
    try { $modPlan = (Get-DotnetOutput $StratumDll change plan $modId --path $cleanDocs) -join "`n" } finally { Pop-Location }
    $modUntouched = ([System.IO.File]::ReadAllText((Join-Path $cleanDocs 'stratum.json'))) -notmatch '"Color"'
    Invoke-Dotnet $StratumDll change plan $modId --apply --path $cleanDocs
    $modAgain = (Get-DotnetOutput $StratumDll model apply --from (Join-Path $modDir 'modelo\catalog.json') --path $cleanDocs --dry-run) -join "`n"
    if ($modShow -like '*1. Modelo de Catalog editado en el Studio*' -and $modShow -like ('*' + [char]0x00B7 + ' a' + [char]0x00F1 + 'ade el enumerado Color (Red, Green)*') `
        -and $modPlan -notlike ('*' + [char]0x2715 + '*') -and $modPlan -like '*1 cambio(s) por aplicar*' -and $modUntouched `
        -and ([System.IO.File]::ReadAllText((Join-Path $cleanDocs 'stratum.json'))) -match '"Color"' -and $modAgain -like '*Nada que cambiar*') {
        Pass 'change mode: a model saved in the change is described in words, planned on a copy and applied once'
    } else { $modShow; $modPlan; $modAgain; Fail 'change mode (0.90)' }
    # 0.91: a design proposal is checked on a copy: each step in words, OK or failing; with failures nothing is added;
    # when it works it goes to diseno.md (and its reasons to ## Decisiones), the system untouched.
    $null = Get-DotnetOutput $StratumDll change new ('Propuesta de dise' + [char]0x00F1 + 'o') --services Catalog --path $cleanDocs
    $propDir = (Get-ChildItem (Join-Path $cleanDocs 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-*-propuesta-de-diseno' } | Select-Object -First 1).FullName
    $propId = ((Split-Path $propDir -Leaf) -split '-')[0..1] -join '-'
    $propBadFile = Join-Path $Work 'proposal-bad.json'
    $propOkFile = Join-Path $Work 'proposal-ok.json'
    [System.IO.File]::WriteAllText($propBadFile, '{"steps":[{"service":null,"command":"stratum enum add Size --values \"S, M, L\""},{"service":"Catalog","command":"stratum entity operation add Nope Archive"}]}')
    [System.IO.File]::WriteAllText($propOkFile, '{"steps":[{"service":"Catalog","command":"stratum enum add Size --values \"S, M, L\"","why":"R1 las tallas"}],"decisions":"Las tallas son fijas."}')
    $propBad = (Get-DotnetOutput $StratumDll change propose $propId --from $propBadFile --apply --path $cleanDocs) -join "`n"
    $propDesign = Join-Path $propDir 'diseno.md'
    $propClean = -not ([System.IO.File]::ReadAllLines($propDesign) | Where-Object { $_ -like 'stratum *' })
    $propOk = (Get-DotnetOutput $StratumDll change propose $propId --from $propOkFile --apply --path $cleanDocs) -join "`n"
    $propAgain = (Get-DotnetOutput $StratumDll change propose $propId --from $propOkFile --path $cleanDocs) -join "`n"
    $propText = [System.IO.File]::ReadAllText($propDesign)
    $cross = [char]0x2715; $check = [char]0x2713
    if ($propBad -like "*$cross 1. Lista de valores Size: S, M, L*" -and $propBad -like '*falta el servicio*' -and $propBad -like "*No existe la entidad 'Nope'*" `
        -and $propBad -like ('*no se ha a' + [char]0x00F1 + 'adido nada*') -and $propClean `
        -and $propOk -like "*$check 1. Lista de valores Size: S, M, L*" -and $propOk -like ('*A' + [char]0x00F1 + 'adidos 1 paso(s)*') `
        -and ([regex]::Matches($propText, '(?m)^stratum enum add Size')).Count -eq 1 -and $propText -like '*Las tallas son fijas*' -and $propText -like '*R1 las tallas*' `
        -and ([System.IO.File]::ReadAllText((Join-Path $cleanDocs 'stratum.json'))) -notmatch '"Size"' `
        -and $propAgain -like ('*ya est' + [char]0x00E1 + 'n en el dise' + [char]0x00F1 + 'o*')) {
        Pass 'change propose: a design proposal is checked on a copy (OK/failing in words), added only when it works, never repeated'
    } else { $propBad; $propOk; $propAgain; Fail 'change propose (0.91)' }
    # 0.92: what looks wrong in a design is said before applying it (states that lead nowhere, commands outside ## Modelo),
    # and once applied nothing is pending, although it has the states of an entity step by step.
    $null = Get-DotnetOutput $StratumDll change new 'Paquetes con estado' --services Catalog --path $cleanDocs
    $stDir = (Get-ChildItem (Join-Path $cleanDocs 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-*-paquetes-con-estado' } | Select-Object -First 1).FullName
    $stId = ((Split-Path $stDir -Leaf) -split '-')[0..1] -join '-'
    $stFile = Join-Path $stDir 'diseno.md'
    $stText = "# $stId`n`n## Modelo`n`n### Catalog`n`n$fence" + "bash`n" + (@(
        'stratum enum add BoxStatus --values "Open, Closed, Broken"',
        'stratum add entity Box --props "Code:string, Status:BoxStatus"',
        'stratum entity operation add Box Close',
        'stratum entity lifecycle Box --state Status --transition "Close: Open -> Closed"',
        'stratum entity operation add Box Fail',
        'stratum entity lifecycle Box --state Status --transition "Close: Open -> Closed" --transition "Fail: Open -> DESTINO"') -join "`n") + "`n$fence`n"
    [System.IO.File]::WriteAllText($stFile, $stText.Replace('DESTINO', 'Open'))
    $stBad = (Get-DotnetOutput $StratumDll change analyze $stId --path $cleanDocs) -join "`n"
    [System.IO.File]::WriteAllText($stFile, $stText.Replace('DESTINO', 'Broken').Replace('## Modelo', '## Otra cosa'))
    $stOut = (Get-DotnetOutput $StratumDll change analyze $stId --path $cleanDocs) -join "`n"
    [System.IO.File]::WriteAllText($stFile, $stText.Replace('DESTINO', 'Broken'))
    $stOk = (Get-DotnetOutput $StratumDll change analyze $stId --path $cleanDocs) -join "`n"
    Invoke-Dotnet $StratumDll change plan $stId --apply --path $cleanDocs
    $stAgain = (Get-DotnetOutput $StratumDll change plan $stId --path $cleanDocs) -join "`n"
    if ($stBad -like '*Fail sale de Open y vuelve a Open*' -and $stBad -like '*lleva a Broken*' -and $stOut -like '*6 comandos fuera de*' `
        -and $stOk -notlike '*lleva a Broken*' -and $stOk -notlike '*comandos fuera de*' -and $stAgain -like '*ya tiene todo lo que pide*') {
        Pass 'change design: states that lead nowhere and commands outside ## Modelo are said; once applied nothing is pending'
    } else { $stBad; $stOut; $stAgain; Fail 'change design warnings (0.92)' }
    # 0.94: the next thing to do in a change, and what is badly written in its requirements.
    $null = Get-DotnetOutput $StratumDll change new 'Siguiente paso' --services Catalog --path $cleanDocs
    $nxDir = (Get-ChildItem (Join-Path $cleanDocs 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-*-siguiente-paso' } | Select-Object -First 1).FullName
    $nxId = ((Split-Path $nxDir -Leaf) -split '-')[0..1] -join '-'
    $nxNow = { ((Get-DotnetOutput $StratumDll change show $nxId --path $cleanDocs) -split "`n" | Where-Object { $_ -like 'Ahora: *' }) -join ' ' }
    $nxUtf8 = New-Object System.Text.UTF8Encoding($false)
    $nx1 = & $nxNow
    $nxProposal = Join-Path $nxDir 'propuesta.md'
    [System.IO.File]::WriteAllText($nxProposal, [System.IO.File]::ReadAllText($nxProposal).Replace('_(por completar)_', 'Porque hace falta'), $nxUtf8)
    $nx2 = & $nxNow
    $nxFence = '```'
    $nxWrong = ([string][char]0x00B4) * 3
    $nxBody = @(('## R1 ' + [char]0x00B7 + ' Avisar'), '', '{0}CUANDO pasa algo, EL SISTEMA DEBE avisar.', '', '{1}gherkin', 'Escenario: Avisa', '  Cuando pasa', '  Entonces avisa', '{1}', '') -join "`n"
    $nxFile = Join-Path $nxDir 'requisitos.md'
    [System.IO.File]::WriteAllText($nxFile, "# Requisitos`n`n**Servicio:** Catalog`n`n" + ($nxBody -f '', $nxWrong), $nxUtf8)
    $nxBad = (Get-DotnetOutput $StratumDll change analyze $nxId --path $cleanDocs) -join "`n"
    $nx3 = & $nxNow
    [System.IO.File]::WriteAllText($nxFile, "# Requisitos`n`n" + ($nxBody -f "**Servicio:** Catalog`n`n", $nxFence), $nxUtf8)
    $nx4 = & $nxNow
    if ($nx1 -like '*Completa la propuesta*' -and $nx2 -like '*primer requisito*' -and $nxBad -like '*fuera de un requisito*' -and $nxBad.Contains("usa $nxWrong") `
        -and $nx3 -like '*Arregla los requisitos*' -and $nx4 -like ('*Haz el dise' + [char]0x00F1 + 'o*')) {
        Pass 'change: the next thing to do, step by step; requirements badly written by hand are pointed out'
    } else { $nx1; $nx2; $nxBad; $nx3; $nx4; Fail 'change: next step (0.94)' }
    # 0.95: a handler from a form (with its repository query) and the test of a scenario, filled in from its own words.
    # The service is built and the test run: what the guides write has to compile and pass.
    $gd = Join-Path $Work 'guides'
    New-Item -ItemType Directory -Path $gd -Force | Out-Null
    $gdSales = Join-Path $gd 'sales'
    $gdNotices = Join-Path $gd 'notices'
    foreach ($pair in @(@('Sales', $gdSales), @('Notices', $gdNotices))) { $null = Get-DotnetOutput $StratumDll new $pair[0] -o $pair[1] --architecture clean-ddd --package-source $Pkgs }
    $null = Get-DotnetOutput $StratumDll add entity Order --props 'Number:string, Total:decimal' --path $gdSales
    $null = Get-DotnetOutput $StratumDll add entity Notice --props 'OrderId:guid, Message:string' --path $gdNotices
    foreach ($s in @($gdSales, $gdNotices)) { $null = Get-DotnetOutput $StratumDll messaging on --broker inMemory --path $s }
    $null = Get-DotnetOutput $StratumDll events on Order --path $gdSales
    $null = Get-DotnetOutput $StratumDll subscribe $gdSales Order.Created --path $gdNotices
    $gdForm = Join-Path $gd 'handler.json'
    [System.IO.File]::WriteAllText($gdForm, '{"entity":"Notice","once":["OrderId"],"values":{"OrderId":"event:Id","Message":"text:Pedido {Number}: {Total:0.00} EUR"}}', $nxUtf8)
    Invoke-Dotnet $StratumDll handler Order.Created --from $gdForm --apply --path $gdNotices
    $null = Get-DotnetOutput $StratumDll change new 'Avisos' --services Notices --path $gd
    $gdChange = (Get-ChildItem (Join-Path $gd 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-01-*' } | Select-Object -First 1).FullName
    $gdDot = [char]0x00B7
    $gdText = @("# Requisitos", '', "## R1 $gdDot Un pedido avisa", '', '**Servicio:** notices', '', 'CUANDO sales crea un pedido, EL SISTEMA DEBE avisar.', '', ($nxFence + 'gherkin'),
        'Escenario: Un pedido avisa', ('  Cuando notices recibe que se cre' + [char]0x00F3 + ' el pedido'), '  Entonces hay un aviso que dice "Pedido"', $nxFence, '') -join "`n"
    [System.IO.File]::WriteAllText((Join-Path $gdChange 'requisitos.md'), $gdText, $nxUtf8)
    Invoke-Dotnet $StratumDll change test CAM-01 'Un pedido avisa' --apply --path $gd
    $gdHandler = [System.IO.File]::ReadAllText((Join-Path $gdNotices 'src\Notices.Application\Events\Sales\OrderCreatedHandler.cs'))
    $gdTest = [System.IO.File]::ReadAllText((Join-Path $gdNotices 'tests\Notices.Api.Tests\Changes\Cam01Tests.cs'))
    if ($gdHandler.Contains('ExistsAsync(integrationEvent.Id, cancellationToken)') -and $gdTest.Contains("CAM-01 $gdDot Un pedido avisa") -and $gdTest.Contains('Assert.Contains("Pedido", notice.Message')) {
        Pass 'stratum handler and change test: written from a form'
    } else { $gdHandler; $gdTest; Fail 'handler and test guides (0.95)' }
    # 0.97: a value that can't be repeated, and the test of a scenario that starts at the API (they run below).
    $null = Get-DotnetOutput $StratumDll add entity Customer --props 'Name:string, Email:string' --path $gdNotices
    $null = Get-DotnetOutput $StratumDll rule set Customer.Email --format email --unique --path $gdNotices
    $uqText = @('', "## R2 $gdDot Email repetido", '', '**Servicio:** notices', '', 'CUANDO se crea un cliente con un email repetido, EL SISTEMA DEBE rechazarlo.', '', ($nxFence + 'gherkin'),
        'Escenario: Un email repetido se rechaza', '  Dado un cliente con el email ana@correo.com', '  Cuando se crea otro cliente con el email ANA@correo.com',
        '  Entonces la API responde 422 y no se guarda', $nxFence, '') -join "`n"
    [System.IO.File]::AppendAllText((Join-Path $gdChange 'requisitos.md'), $uqText, $nxUtf8)
    $null = Get-DotnetOutput $StratumDll change test CAM-01 'Un email repetido se rechaza' --apply --path $gd
    $uqTest = [System.IO.File]::ReadAllText((Join-Path $gdNotices 'tests\Notices.Api.Tests\Changes\Cam01Tests.cs'))
    if ($uqTest.Contains('Email: "ANA@correo.com"') -and -not $uqTest.Contains('Assert.Fail')) { Pass 'a unique value, and the test of a scenario of the API' } else { $uqTest; Fail 'unique values and API tests (0.97)' }
    # 0.96: undoing an applied change: the system exactly as it was; your code, only with --force, and a copy of it kept.
    function Get-UndoFiles {
        (Get-ChildItem $gd -Recurse -File | Where-Object { $_.FullName -notmatch '[\\/](docs|bin|obj)[\\/]' } | Sort-Object FullName |
            ForEach-Object { $_.FullName + ' ' + (Get-FileHash $_.FullName -Algorithm MD5).Hash }) -join "`n"
    }
    $null = Get-DotnetOutput $StratumDll change new 'Clientes' --services clients --path $gd
    $unBefore = Get-UndoFiles
    $null = Get-DotnetOutput $StratumDll change plan CAM-02 --apply --path $gd
    $unProgram = Join-Path $gd 'clients\src\Clients.Api\Program.cs'
    $unMade = Test-Path $unProgram
    Add-Content -Path $unProgram -Value '// mine' -Encoding Ascii
    $unPlan = (Get-DotnetOutput $StratumDll change undo CAM-02 --path $gd) -join "`n"
    $unStill = Test-Path $unProgram
    $null = Get-DotnetOutput $StratumDll change undo CAM-02 --apply --force --path $gd
    $unFolder = (Get-ChildItem (Join-Path $gd 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-02-*' } | Select-Object -First 1).FullName
    $unCopy = @(Get-ChildItem $unFolder -Recurse -File -Filter 'Program.cs')
    if ($unMade -and $unStill -and $unPlan.Contains('Program.cs') -and $unCopy.Count -eq 1 -and [System.IO.File]::ReadAllText($unCopy[0].FullName).Contains('// mine') `
        -and -not (Test-Path (Join-Path $gd 'clients\src')) -and (Get-UndoFiles) -eq $unBefore) {
        Pass 'stratum change undo: the system as it was, and a copy of your code'
    } else { $unPlan; Fail 'change undo (0.96)' }
    # 0.98: deployed to a Linux server from GitHub: the workflow and the server's script, on and off (smoke-test.sh runs them).
    $cd = Join-Path $Work 'cd'
    if (Test-Path $cd) { Remove-Item $cd -Recurse -Force }
    Copy-Item $gd $cd -Recurse
    [System.IO.File]::WriteAllText((Join-Path $cd 'stratum.workspace.json'), '{"github":{"layout":"system","repository":"acme/follow"}}', $nxUtf8)
    $null = Get-DotnetOutput $StratumDll deploy github on --path $cd   # expected to fail: it doesn't deploy with Docker yet
    $cdRejected = $LASTEXITCODE -ne 0
    $null = Get-DotnetOutput $StratumDll gateway on --path $cd
    $null = Get-DotnetOutput $StratumDll deploy add docker --public-url https://1-2-3-4.sslip.io --path $cd
    $cdOn = (Get-DotnetOutput $StratumDll deploy github on --manual --path $cd) -join "`n"
    $cdFlow = Join-Path $cd '.github\workflows\deploy.yml'
    $cdServer = Join-Path $cd '.github\deploy\server.sh'
    $cdMade = (Test-Path $cdFlow) -and (Test-Path $cdServer)
    $cdText = if ($cdMade) { [System.IO.File]::ReadAllText($cdFlow) } else { '' }
    $cdUnix = $cdMade -and -not [System.IO.File]::ReadAllText($cdServer).Contains("`r") -and -not $cdText.Contains("`r")
    $null = Get-DotnetOutput $StratumDll deploy github off --path $cd
    if ($cdRejected -and $cdUnix -and $cdText.Contains('workflow_dispatch') -and -not $cdText.Contains('push:') -and $cdText.Contains("PUBLIC_URL: 'https://1-2-3-4.sslip.io'") `
        -and $cdOn.Contains('gh secret set DEPLOY_SSH_KEY') -and -not (Test-Path $cdFlow) -and -not (Test-Path $cdServer)) {
        Pass 'deploy github: the workflow and the script of the server, on and off'
    } else { $cdOn; $cdText; Fail 'deploy github (0.98)' }
    # 0.98.1: after applying a change, what it touches and who listens to its events is built: a new field of the event
    # breaks a test of the other service, and --fix writes the null it needs. Projects of their own: seconds, no packages.
    $cb = Join-Path $Work 'change-build'
    if (Test-Path $cb) { Remove-Item $cb -Recurse -Force }
    $cbSales = Join-Path $cb 'sales'
    $cbNotices = Join-Path $cb 'notices'
    $null = Get-DotnetOutput $StratumDll new Sales -o $cbSales --architecture clean-ddd
    $null = Get-DotnetOutput $StratumDll new Notices -o $cbNotices --architecture clean-ddd
    $null = Get-DotnetOutput $StratumDll add entity Order --props 'Number:string, Total:decimal' --path $cbSales
    $null = Get-DotnetOutput $StratumDll add entity Notice --props 'OrderId:guid, Message:string' --path $cbNotices
    foreach ($cbService in @($cbSales, $cbNotices)) { $null = Get-DotnetOutput $StratumDll messaging on --broker inMemory --path $cbService }
    $null = Get-DotnetOutput $StratumDll events on Order --path $cbSales
    $null = Get-DotnetOutput $StratumDll subscribe $cbSales Order.Created --path $cbNotices
    foreach ($cbService in @($cbSales, $cbNotices)) {
        Get-ChildItem $cbService -File | Where-Object { $_.Name -like '*.slnx' -or $_.Name -like 'Directory.*' } | Remove-Item -Force
    }
    $cbHead = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>'
    [System.IO.File]::WriteAllText((Join-Path $cbSales 'toy.csproj'), ($cbHead + '</Project>'), $nxUtf8)
    [System.IO.File]::WriteAllText((Join-Path $cbNotices 'toy.csproj'), ($cbHead + '<ItemGroup><Compile Include="src/**/IntegrationEvents/**/*.cs;tests/**/Changes/*.cs;tests/**/TestEvents.g.cs;stub.cs" /></ItemGroup></Project>'), $nxUtf8)
    [System.IO.File]::WriteAllText((Join-Path $cbNotices 'stub.cs'), 'namespace Stratum.Messaging { public abstract record IntegrationEvent; [AttributeUsage(AttributeTargets.Class)] public sealed class IntegrationEventAttribute(string topic) : Attribute { public string Topic => topic; } }', $nxUtf8)
    $cbFolder = Join-Path $cbNotices 'tests\Notices.Api.Tests\Changes'
    $null = New-Item -ItemType Directory -Force $cbFolder
    $cbTests = Join-Path $cbFolder 'Cam00Tests.cs'
    $cbCode = @('using Notices.IntegrationEvents.Sales;', 'namespace Notices.Api.Tests.Changes;', 'internal static class Cam00Tests', '{',
        '    public static OrderCreated One() => new OrderCreated(Guid.NewGuid(), "a, b", 3m);',
        '    public static OrderCreated Two() => TestEvents.OrderCreated(Number: "a");', '}', '') -join "`r`n"
    [System.IO.File]::WriteAllText($cbTests, $cbCode, $nxUtf8)
    $null = Get-DotnetOutput $StratumDll change new 'Cliente' --services sales --path $cb
    $cbChange = (Get-ChildItem (Join-Path $cb 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-01-*' } | Select-Object -First 1).FullName
    $cbDesign = Join-Path $cbChange 'diseno.md'
    $cbStep = @('### sales', '', ($nxFence + 'bash'), 'stratum entity update Order --props "Number:string, CustomerId:guid?, Total:decimal"', $nxFence, '', '## Decisiones') -join "`n"
    [System.IO.File]::WriteAllText($cbDesign, [System.IO.File]::ReadAllText($cbDesign).Replace('## Decisiones', $cbStep), $nxUtf8)
    $cbPlan = (Get-DotnetOutput $StratumDll change plan CAM-01 --path $cb) -join "`n"
    $null = Get-DotnetOutput $StratumDll change plan CAM-01 --apply --path $cb
    $cbBad = (Get-DotnetOutput $StratumDll change build CAM-01 --path $cb) -join "`n"   # expected to fail: checked through $LASTEXITCODE
    $cbFailed = $LASTEXITCODE -ne 0
    $cbFix = (Get-DotnetOutput $StratumDll change build CAM-01 --fix --path $cb) -join "`n"
    $cbFixed = $LASTEXITCODE -eq 0
    $null = Get-DotnetOutput $StratumDll clean --path $cb
    if ($cbPlan.Contains('Cam00Tests.cs') -and $cbFailed -and $cbBad.Contains('CustomerId') -and $cbFixed -and -not (Test-Path (Join-Path $cbNotices 'obj')) `
        -and [System.IO.File]::ReadAllText($cbTests).Contains('new OrderCreated(Guid.NewGuid(), "a, b", null, 3m)')) {
        Pass 'change build: what a new field of an event breaks in another service, and its fix'
    } else { $cbPlan; $cbBad; $cbFix; Fail 'change build (0.98.1)' }
    # 0.99: the rules of the architecture: a change that breaks one isn't applied, and stratum check gives one verdict.
    $ar = Join-Path $Work 'rules'
    if (Test-Path $ar) { Remove-Item $ar -Recurse -Force }
    $arSales = Join-Path $ar 'sales'
    $arNotices = Join-Path $ar 'notices'
    $null = Get-DotnetOutput $StratumDll new Sales -o $arSales --architecture clean-ddd
    $null = Get-DotnetOutput $StratumDll new Notices -o $arNotices --architecture clean-ddd
    $null = Get-DotnetOutput $StratumDll add entity Order --props 'Number:string, Email:string' --path $arSales
    $null = Get-DotnetOutput $StratumDll events on Order --path $arSales
    $null = Get-DotnetOutput $StratumDll rules init --path $ar
    $null = Get-DotnetOutput $StratumDll rules add never notices sales --because 'Los avisos no saben de ventas' --path $ar
    $arOk = (Get-DotnetOutput $StratumDll check --path $ar) -join "`n"
    $arReady = $LASTEXITCODE -eq 0
    $null = Get-DotnetOutput $StratumDll change new 'Avisar' --services notices --path $ar
    $arChange = (Get-ChildItem (Join-Path $ar 'docs\cambios') -Directory | Where-Object { $_.Name -like 'CAM-01-*' } | Select-Object -First 1).FullName
    $arDesign = Join-Path $arChange 'diseno.md'
    $arStep = @('### notices', '', ($nxFence + 'bash'), 'stratum subscribe sales Order.Created', $nxFence, '', '## Decisiones') -join "`n"
    [System.IO.File]::WriteAllText($arDesign, [System.IO.File]::ReadAllText($arDesign).Replace('## Decisiones', $arStep), $nxUtf8)
    $arPlan = (Get-DotnetOutput $StratumDll change plan CAM-01 --path $ar) -join "`n"
    $null = Get-DotnetOutput $StratumDll change plan CAM-01 --apply --path $ar   # expected to fail: it breaks A4
    $arStopped = $LASTEXITCODE -ne 0 -and -not [System.IO.File]::ReadAllText((Join-Path $arNotices 'stratum.json')).Contains('subscriptions')
    $null = Get-DotnetOutput $StratumDll rules allow A4 notices --because 'Lo pide R1' --path $ar
    $null = Get-DotnetOutput $StratumDll change plan CAM-01 --apply --path $ar
    $arApplied = [System.IO.File]::ReadAllText((Join-Path $arNotices 'stratum.json')).Contains('subscriptions')
    [System.IO.File]::WriteAllText((Join-Path $arSales 'src\Sales.Domain\Mine.cs'), "using Microsoft.EntityFrameworkCore;`r`n", $nxUtf8)
    $arBad = (Get-DotnetOutput $StratumDll check --path $ar) -join "`n"   # expected to fail: checked through $LASTEXITCODE
    $arRejected = $LASTEXITCODE -ne 0
    if ($arReady -and $arPlan.Contains('Los avisos no saben de ventas') -and $arStopped -and $arApplied -and $arRejected -and $arBad.Contains('sales/src/Sales.Domain/Mine.cs:1')) {
        Pass 'architecture rules: a change that breaks one is not applied, and stratum check gives one verdict'
    } else { $arOk; $arPlan; $arBad; Fail 'architecture rules (0.99)' }
    # 1.0: stratum eject, the system as an ordinary .NET solution in another folder; the original stays.
    $ej = Join-Path $Work 'eject'
    $ejOut = Join-Path $Work 'ejected'
    foreach ($folder in @($ej, $ejOut)) { if (Test-Path $folder) { Remove-Item $folder -Recurse -Force } }
    $ejSales = Join-Path $ej 'sales'
    $ejNotices = Join-Path $ej 'notices'
    $null = Get-DotnetOutput $StratumDll new Sales -o $ejSales --architecture clean-ddd
    $null = Get-DotnetOutput $StratumDll new Notices -o $ejNotices
    $null = Get-DotnetOutput $StratumDll add entity Order --props 'Number:string, Total:decimal' --path $ejSales
    $null = Get-DotnetOutput $StratumDll add entity Notice --props 'Text:string' --path $ejNotices
    foreach ($service in @($ejSales, $ejNotices)) { $null = Get-DotnetOutput $StratumDll messaging on --broker kafka --path $service }
    $null = Get-DotnetOutput $StratumDll events on Order --path $ejSales
    $null = Get-DotnetOutput $StratumDll subscribe $ejSales Order.Created --path $ejNotices
    $null = Get-DotnetOutput $StratumDll aspire --path $ej
    $null = Get-DotnetOutput $StratumDll gateway on --path $ej
    $ejText = (Get-DotnetOutput $StratumDll eject --path $ej --output $ejOut) -join "`n"
    $ejDone = $LASTEXITCODE -eq 0
    $ejLeft = @(Get-ChildItem $ejOut -Recurse -File | Where-Object { $_.Name -like '*.g.cs' -or $_.Name -like 'stratum*.json' })
    if ($ejDone -and $ejLeft.Count -eq 0 -and (Test-Path (Join-Path $ejOut 'sales\src\Sales.Domain\Orders\Order.Generated.cs')) -and (Test-Path (Join-Path $ejSales 'stratum.json'))) {
        Pass 'eject: the system without Stratum, in another folder; the original stays the same'
    } else { $ejText; $ejLeft; Fail 'eject (1.0)' }
    Invoke-Dotnet build (Join-Path $ejOut 'sales\src\Sales.Application') -v quiet --nologo
    Pass 'eject: the application layer builds from its own source'
    # 1.1: MongoDB as the database of a service: documents instead of tables, no migrations.
    $mg = Join-Path $Work 'mongo'
    if (Test-Path $mg) { Remove-Item $mg -Recurse -Force }
    $mgOrders = Join-Path $mg 'orders'
    $null = Get-DotnetOutput $StratumDll new Orders -o $mgOrders --architecture clean-ddd
    $null = Get-DotnetOutput $StratumDll valueobject add Money --props 'Currency:string, Amount:decimal' --path $mgOrders
    $null = Get-DotnetOutput $StratumDll add entity Order --props 'Number:string, Total:Money' --db mongodb --path $mgOrders
    $null = Get-DotnetOutput $StratumDll aspire --name Shop --path $mg
    $mgNew = (Get-DotnetOutput $StratumDll entity update Order --props 'Number:string, Total:Money, Notes:string' --path $mgOrders --dry-run) -join "`n"
    $mgConfig = Get-Content (Join-Path $mgOrders 'src\Orders.Infrastructure\Persistence\Orders\OrderConfiguration.g.cs') -Raw
    $mgHost = Get-Content (Join-Path $mg 'Shop.AppHost\StratumServices.g.cs') -Raw
    if ($mgConfig.Contains('ToCollection("orders")') -and $mgConfig.Contains('OwnsOne(e => e.Total') -and $mgHost.Contains('--replSet rs0') -and $mgNew.Contains('updateMany')) {
        Pass 'MongoDB: documents, a replica set, no migrations; what a change leaves in the documents'
    } else { $mgConfig; $mgNew; Fail 'MongoDB (1.1)' }
    # 1.2: turning the sign-in on with an ApiFactory.cs of yours, and a repository on master.
    $nw = Join-Path $Work 'v12'
    if (Test-Path $nw) { Remove-Item $nw -Recurse -Force }
    $nwOrders = Join-Path $nw 'orders'
    $null = Get-DotnetOutput $StratumDll new Orders -o $nwOrders --architecture clean-ddd --package-source $Pkgs
    $null = Get-DotnetOutput $StratumDll add entity Order --props 'Number:string, Total:decimal' --db postgres --path $nwOrders
    $nwTests = Join-Path $nwOrders 'tests\Orders.Api.Tests'
    $nwFactory = Join-Path $nwTests 'ApiFactory.cs'
    [System.IO.File]::AppendAllText($nwFactory, "// mine`n")
    $nwBefore = [System.IO.File]::ReadAllText($nwFactory)
    $null = New-Item -ItemType Directory -Force (Join-Path $nwTests 'Changes')
    $nwMine = @('using System.Net;', '', 'namespace Orders.Api.Tests.Changes;', '', 'public sealed class MineTests(ApiFactory factory) : IClassFixture<ApiFactory>', '{', '    [Fact]', '    public async Task Mine()', '    {',
        '        using var client = factory.CreateClient();', '        using var response = await client.GetAsync(new Uri("/api/v1/orders", UriKind.Relative));', '        Assert.Equal(HttpStatusCode.OK, response.StatusCode);', '    }', '}', '') -join "`n"
    [System.IO.File]::WriteAllText((Join-Path $nwTests 'Changes\MineTests.cs'), $nwMine)
    $nwAuth = Get-DotnetOutput $StratumDll feature on auth --path $nwOrders
    if ($nwAuth.Contains('Changes/MineTests.cs') -and [System.IO.File]::ReadAllText($nwFactory) -eq $nwBefore -and (Get-Content (Join-Path $nwTests 'ApiFactory.g.cs') -Raw).Contains('CreateAuthenticatedClient(this ApiFactory factory')) {
        Pass 'sign-in: ApiFactory.cs isn''t needed for it, and your tests that call the API without a user are listed'
    } else { $nwAuth; Fail 'sign-in with an ApiFactory.cs of yours (1.2)' }
    $null = Get-DotnetOutput $StratumDll aspire --name Shop --path $nw
    $null = Get-DotnetOutput $StratumDll gateway on --path $nw
    $null = Get-DotnetOutput $StratumDll backoffice on --path $nw
    if (Get-Command node -ErrorAction SilentlyContinue) {
        $nwModules = Join-Path $nw 'Shop.Backoffice\node_modules'
        $null = New-Item -ItemType Directory -Force (Join-Path $nwModules 'vite')
        [System.IO.File]::WriteAllText((Join-Path $nwModules 'vite\package.json'), '{}')
        $nwHalf = Get-DotnetOutput $StratumDll check --path $nw
        if ($nwHalf.Contains('stratum backoffice repair') -and $nwHalf.Contains('vite')) { Pass 'backoffice: packages left halfway are said' } else { $nwHalf; Fail 'backoffice packages (1.2)' }
        Remove-Item $nwModules -Recurse -Force
    }
    $null = Get-DotnetOutput $StratumDll deploy add docker --path $nw
    [System.IO.File]::WriteAllText((Join-Path $nw 'stratum.workspace.json'), "{ ""gitHub"": { ""repository"": ""acme/shop"", ""layout"": ""system"" } }`n")
    & git -C $nw init -q
    & git -C $nw symbolic-ref HEAD refs/heads/master
    $null = Get-DotnetOutput $StratumDll deploy github on --path $nw
    & git -C $nw -c user.name=smoke -c user.email=smoke@example.com -c core.autocrlf=false -c core.safecrlf=false add -A
    & git -C $nw -c user.name=smoke -c user.email=smoke@example.com commit -q -m base
    $null = Get-DotnetOutput $StratumDll deploy github on --path $nw
    if ((Get-Content (Join-Path $nw '.github\workflows\deploy.yml') -Raw).Contains('branches: [master]')) {
        Pass 'GitHub: a repository on master is deployed from master'
    } else { Fail 'a repository on master (1.2)' }
    # 1.3: what a service asks of the row it points to in its copy of another service, the event map that doesn't alarm when
    # what travels is the same, and the backups of the server. All came out of using it for real.
    $rq = Join-Path $Work 'v13'
    if (Test-Path $rq) { Remove-Item $rq -Recurse -Force }
    $rqDepot = Join-Path $rq 'depot'
    $null = Get-DotnetOutput $StratumDll new Depot -o $rqDepot --architecture vertical-slice --package-source $Pkgs
    $null = Get-DotnetOutput $StratumDll enum add ProductState --values 'Draft, OnSale, Retired' --path $rqDepot
    $null = Get-DotnetOutput $StratumDll valueobject add Money --props 'Currency:string, Amount:decimal' --path $rqDepot
    $null = Get-DotnetOutput $StratumDll add entity Product --props 'Name:string, State:ProductState, Stock:int, Price:Money' --path $rqDepot
    $null = Get-DotnetOutput $StratumDll messaging on --broker kafka --path $rqDepot
    $null = Get-DotnetOutput $StratumDll events on Product --path $rqDepot
    foreach ($pair in @(@('Orders', 'clean-ddd'), @('Shop', 'vertical-slice'))) {
        $rqd = Join-Path $rq $pair[0].ToLowerInvariant()
        $null = Get-DotnetOutput $StratumDll new $pair[0] -o $rqd --architecture $pair[1] --package-source $Pkgs
        $null = Get-DotnetOutput $StratumDll add entity Note --props 'Text:string' --path $rqd
        $null = Get-DotnetOutput $StratumDll messaging on --broker kafka --path $rqd
        $null = Get-DotnetOutput $StratumDll replica add $rqDepot Product --fields 'Name, State' --path $rqd
        $null = Get-DotnetOutput $StratumDll type add Line --props 'ProductId:Product, Quantity:int' --path $rqd
        $null = Get-DotnetOutput $StratumDll add entity Sale --props 'Number:string, Lines:Line[], MainId:Product, GiftId:Product?' --path $rqd
        $null = Get-DotnetOutput $StratumDll replica fields $rqDepot Product --fields 'Name, State, Stock' --path $rqd
        $null = Get-DotnetOutput $StratumDll rule set Line.ProductId --requires 'Stock >= 1' --path $rqd
        $null = Get-DotnetOutput $StratumDll rule set Sale.MainId --requires 'State = OnSale|Draft and Stock >= 5' --path $rqd
        $null = Get-DotnetOutput $StratumDll rule set Sale.GiftId --requires 'State != Retired' --path $rqd
    }
    $rqOrders = Join-Path $rq 'orders'
    $rqTypo = Get-DotnetOutput $StratumDll rule set Sale.MainId --requires 'State = Onsale' --dry-run --path $rqOrders
    $rqCheck = Get-Content (Join-Path $rqOrders 'src\Orders.Infrastructure\Persistence\Sales\SaleIntegrity.g.cs') -Raw
    $rqUse = Get-Content (Join-Path $rqOrders 'src\Orders.Application\Sales\SaleCommands.g.cs') -Raw
    $rqSlice = Get-Content (Join-Path $rq 'shop\src\Shop.Api\Features\Sales\SaleEndpoints.g.cs') -Raw
    if ($rqTypo.Contains('nunca vale Onsale: puede ser Draft, OnSale, Retired') `
        -and $rqCheck.Contains('e.Id == mainIdValue && (e.State == "OnSale" || e.State == "Draft") && e.Stock >= 5') `
        -and $rqUse.Contains('command.MainId == entity.MainId ? null : command.MainId') -and $rqSlice.Contains('request.GiftId == entity.GiftId ? null : request.GiftId')) {
        Pass 'rules over another service''s copy: on create, and on update only what changes; a value that never comes is said'
    } else { $rqTypo; $rqCheck; Fail 'rules over a copy (1.3)' }
    $rqFollow = Get-DotnetOutput $StratumDll rule set Money.Currency --pattern '^[A-Z]{3}$' --example EUR --path $rqDepot
    $rqModel = Join-Path $rqOrders 'stratum.json'
    [System.IO.File]::WriteAllText($rqModel, [System.IO.File]::ReadAllText($rqModel).Replace('"example": "EUR"', '"example": "USD"'))
    $rqMap = Get-DotnetOutput $StratumDll events map --path $rq
    $null = Get-DotnetOutput $StratumDll subscribe --sync --path $rqOrders
    $rqMap2 = Get-DotnetOutput $StratumDll events map --path $rq
    if ($rqFollow.Contains('siguen las reglas nuevas') -and $rqMap.Contains('Orders: copia del contrato anticuada (lo que llega es igual)') -and -not $rqMap.Contains('ha cambiado los datos') -and -not $rqMap2.Contains('anticuada')) {
        Pass 'event map: a rule of a field isn''t a change of the event, and it reaches who listens'
    } else { $rqFollow; $rqMap; Fail 'event map with rules (1.3)' }
    $null = Get-DotnetOutput $StratumDll aspire --name Shop --path $rq
    $null = Get-DotnetOutput $StratumDll gateway on --path $rq
    $bkNo = Get-DotnetOutput $StratumDll deploy backups on --path $rq
    $null = Get-DotnetOutput $StratumDll deploy add docker --public-url https://1-2-3-4.sslip.io --path $rq
    $bkOn = Get-DotnetOutput $StratumDll deploy backups on --keep 30 --copy-to fuera:copias/shop --path $rq
    $bkHostPath = Join-Path $rq 'Shop.AppHost\StratumServices.g.cs'
    $bkHost = Get-Content $bkHostPath -Raw
    $bkScript = [System.IO.File]::ReadAllText((Join-Path $rq 'Shop.AppHost\Deploy\backups\backup.g.sh'))
    $null = Get-DotnetOutput $StratumDll deploy backups off --path $rq
    if ($bkNo.Contains('primero stratum deploy add docker --public-url') -and $bkOn.Contains('rclone config') -and $bkHost.Contains('AddContainer("backups"') -and $bkHost.Contains('AddContainer("backups-copy"') `
        -and -not $bkScript.Contains("`r") -and -not (Get-Content $bkHostPath -Raw).Contains('"backups"') -and -not (Test-Path (Join-Path $rq 'Shop.AppHost\Deploy\backups'))) {
        Pass 'backups on the server: on and off (their script, with Linux line endings)'
    } else { $bkNo; $bkOn; Fail 'backups on the server (1.3)' }
    # 1.0: the example of examples/shop, made with its script, so what its README tells is always true.
    $shop = Join-Path $Work 'shop'
    $shopOut = Join-Path $Work 'shop-ejected'
    foreach ($folder in @($shop, $shopOut)) { if (Test-Path $folder) { Remove-Item $folder -Recurse -Force } }
    & (Join-Path $Root 'examples\shop\create.ps1') -Shop $shop -StratumDll $StratumDll *> $null
    $null = Get-DotnetOutput $StratumDll eject --path $shop --output $shopOut
    if ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $shop 'Shop.AppHost')) -and (Test-Path (Join-Path $shop 'Shop.Gateway'))) {
        Pass 'example: examples/shop makes its system, and stratum check approves it'
    } else { Fail 'examples/shop (1.0)' }
    Invoke-Dotnet test $gdNotices -v quiet --nologo 
    Pass 'what the guides write compiles, and all the tests of the service pass (a repeated email is rejected)'
    Invoke-Dotnet $StratumDll feature on mcp --path $clean
    if ((Get-Content (Join-Path $cr 'Catalog.Api\StratumWiring.g.cs') -Raw) -like '*app.MapMcp("/mcp")*' `
        -and (Get-Content (Join-Path $cr 'Catalog.Api\Features\Products\ProductMcpTools.g.cs') -Raw) -like '*Name = "discontinue_product"*' `
        -and (Get-Content (Join-Path $cr 'Catalog.Api\Features\Reviews\ReviewMcpTools.g.cs') -Raw) -like '*Name = "create_review"*' `
        -and (Get-Content (Join-Path $cr 'Catalog.Api\Catalog.Api.csproj') -Raw) -like '*Include="ModelContextProtocol.AspNetCore"*') {
        Pass 'feature mcp: /mcp with the entities'' CRUD and operations as tools'
    } else { Fail 'feature mcp' }
    $full = Join-Path $Work 'full'
    Invoke-Dotnet $StratumDll add entity Supplier --path $full --props 'Name:string'
    Invoke-Dotnet $StratumDll add entity Shipment --path $full --props 'Code:string, SupplierId:Supplier, ProductId:Product?'
    $vOk = (Get-Content (Join-Path $full 'src\Orders.Api\Features\Shipments\ShipmentEndpoints.g.cs') -Raw) -like '*MissingReferencesAsync*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Features\Suppliers\SupplierEndpoints.g.cs') -Raw) -like '*UsedByAsync*' `
        -and (Get-Content (Join-Path $full 'tests\Orders.Api.Tests\Features\ShipmentEndpointsTests.g.cs') -Raw) -like '*await CreateSupplierAsync(client)*'
    $null = Get-DotnetOutput $StratumDll entity operation add Supplier Approve --path $full   # expected to fail: checked through $LASTEXITCODE
    $opRejected = $LASTEXITCODE -ne 0
    $null = Get-DotnetOutput $StratumDll add entity Bad --path $full --props 'X:Nope'   # expected to fail: checked through $LASTEXITCODE
    if ($vOk -and $opRejected -and $LASTEXITCODE -ne 0) { Pass 'vertical slice: references with 400/409 checks and test data' } else { Fail 'vertical references' }
    Invoke-Dotnet $StratumDll enum add ShipmentState --values 'pending, Sent, Delivered' --path $full
    Invoke-Dotnet $StratumDll entity update Shipment --path $full --props 'Code:string, SupplierId:Supplier, ProductId:Product?, State:ShipmentState, Previous:ShipmentState?'
    Invoke-Dotnet $StratumDll enum add ProductLine --values 'Basic, Premium' --path $clean
    Invoke-Dotnet $StratumDll entity operation add Product Reclassify --params 'Line:ProductLine' --path $clean
    $enumOk = (Get-Content (Join-Path $full 'src\Orders.Api\Features\Enums.g.cs') -Raw) -like '*public enum ShipmentState*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Features\Shipments\ShipmentConfiguration.g.cs') -Raw) -like '*HasConversion<string>()*' `
        -and (Get-Content (Join-Path $full 'tests\Orders.Api.Tests\Orders.Api.Tests.csproj') -Raw) -like '*<Using Include="Orders.Api.Features" />*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Domain\Enums.g.cs') -Raw) -like '*public enum ProductLine*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Domain\Products\Product.Reclassify.cs') -Raw) -like '*ProductLine line*'
    $null = Get-DotnetOutput $StratumDll enum remove ShipmentState --path $full   # expected to fail: in use
    if ($enumOk -and $LASTEXITCODE -ne 0) { Pass 'enums: C# enum, stored as text, usable in properties and operations' } else { Fail 'enums' }
    # Lists: of basic types, of enums and of objects (item types, own table, replaced on update). The tests of "full"
    # and "clean" (run at the end) create, read and update them against a real database.
    Invoke-Dotnet $StratumDll type add ShipmentLine --props 'Sku:string, Quantity:int, State:ShipmentState, Note:string?' --path $full
    Invoke-Dotnet $StratumDll entity update Shipment --path $full --props 'Code:string, SupplierId:Supplier, ProductId:Product?, State:ShipmentState, Previous:ShipmentState?, Tags:string[], States:ShipmentState[], Lines:ShipmentLine[]'
    Invoke-Dotnet $StratumDll type add BundleLine --props 'Sku:string, Price:decimal, Line:ProductLine' --path $clean
    Invoke-Dotnet $StratumDll add entity Bundle --path $clean --props 'Name:string, Codes:int[], Lines:BundleLine[]'
    $shipConfig = Get-Content (Join-Path $full 'src\Orders.Api\Features\Shipments\ShipmentConfiguration.g.cs') -Raw
    $listsOk = (Get-Content (Join-Path $full 'src\Orders.Api\Features\Types.g.cs') -Raw) -like '*public sealed class ShipmentLine*' `
        -and $shipConfig -like '*OwnsMany(e => e.Lines*' -and $shipConfig -like '*ToTable("shipment_lines")*' -and $shipConfig -like '*PrimitiveCollection(e => e.States)*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Features\Shipments\ShipmentContracts.g.cs') -Raw) -like '*IReadOnlyList<ShipmentLineContract> Lines*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Domain\Types.g.cs') -Raw) -like '*public sealed class BundleLine*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Domain\Bundles\Bundle.g.cs') -Raw) -like '*Lines = `[.. lines`];*'
    $null = Get-DotnetOutput $StratumDll type remove ShipmentLine --path $full   # expected to fail: in use
    $removeFailed = $LASTEXITCODE -ne 0
    $null = Get-DotnetOutput $StratumDll add entity Bad --path $full --props 'Tags:string[]?'   # expected to fail: optional list
    if ($listsOk -and $removeFailed -and $LASTEXITCODE -ne 0) { Pass 'lists: string[], enum[] and item types (own table, replaced on update)' } else { Fail 'lists' }
    # Relations between entities (1-N, 1-1, what deleting does) and compositions (one item inside the entity).
    Invoke-Dotnet $StratumDll type add PostalAddress --props 'Street:string, City:string, Zip:string?' --path $full
    Invoke-Dotnet $StratumDll add entity Profile --path $full --props 'Bio:string?'
    Invoke-Dotnet $StratumDll relation add Profile Supplier --one-to-one --on-delete cascade --path $full
    Invoke-Dotnet $StratumDll relation add Shipment.CarrierId Supplier --optional --on-delete set-null --path $full
    Invoke-Dotnet $StratumDll relation compose Supplier.Address PostalAddress --path $full
    Invoke-Dotnet $StratumDll relation compose Supplier.Billing PostalAddress --optional --path $full
    Invoke-Dotnet $StratumDll type add Dimensions --props 'Width:decimal, Height:decimal' --path $clean
    Invoke-Dotnet $StratumDll add entity Manual --path $clean --props 'Title:string'
    Invoke-Dotnet $StratumDll relation add Manual Product --one-to-one --on-delete cascade --path $clean
    Invoke-Dotnet $StratumDll relation compose Product.Size Dimensions --optional --path $clean
    $rf = Join-Path $full 'src\Orders.Api\Features'
    $supplierConfig = Get-Content (Join-Path $rf 'Suppliers\SupplierConfiguration.g.cs') -Raw
    $relOk = (Get-Content (Join-Path $rf 'Profiles\ProfileConfiguration.g.cs') -Raw) -like '*WithOne().HasForeignKey<global::Orders.Api.Features.Profiles.Profile>(e => e.SupplierId).OnDelete(DeleteBehavior.Cascade)*' `
        -and (Get-Content (Join-Path $rf 'Shipments\ShipmentConfiguration.g.cs') -Raw) -like '*HasForeignKey(e => e.CarrierId).OnDelete(DeleteBehavior.SetNull)*' `
        -and $supplierConfig -like '*OwnsOne(e => e.Address*' -and $supplierConfig -like '*Navigation(e => e.Address).IsRequired()*' `
        -and (Get-Content (Join-Path $rf 'Profiles\ProfileEndpoints.g.cs') -Raw) -like '*DuplicateReferencesAsync*' `
        -and (Get-Content (Join-Path $rf 'Shipments\ShipmentEndpoints.g.cs') -Raw) -like '*Guid? carrierId*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Manuals\ManualIntegrity.g.cs') -Raw) -like '*DuplicateReferenceAsync*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Products\ProductConfiguration.g.cs') -Raw) -like '*OwnsOne(e => e.Size*' `
        -and ((Get-DotnetOutput $StratumDll relation list --path $full) -join "`n") -like '*Profile.SupplierId*Supplier*1*1*'
    $null = Get-DotnetOutput $StratumDll relation add Shipment.OtherId Supplier --on-delete set-null --path $full   # expected to fail: set-null needs optional
    if ($relOk -and $LASTEXITCODE -ne 0) { Pass 'relations: 1-1 (unique), on delete cascade / set null, ?supplierId= filter, compositions (OwnsOne)' } else { Fail 'relations' }
    # Value objects (stratum valueobject): partial records valid from their constructor, EF Core complex types (one,
    # optional, a list as JSON), a single-value one as a column with a conversion. "full" and "clean" are built and tested below.
    Invoke-Dotnet $StratumDll valueobject add Money --props 'Currency:string, Value:decimal' --path $full
    Invoke-Dotnet $StratumDll rule set Money.Currency --pattern '^[A-Z]{3}$' --example EUR --path $full
    Invoke-Dotnet $StratumDll valueobject add EmailAddress --props 'Value:string' --path $full
    Invoke-Dotnet $StratumDll rule set EmailAddress.Value --format email --path $full
    # A value object inside the items of a list (0.70): Receipt.Amount:Money as JSON in its column, Receipt.Mail as its value.
    Invoke-Dotnet $StratumDll type add Receipt --props 'Label:string, Amount:Money, Tip:Money?, Mail:EmailAddress' --path $full
    Invoke-Dotnet $StratumDll add entity Wallet --path $full --props 'Owner:string, Credit:Money, Discount:Money?, Prices:Money[], Contact:EmailAddress, Backup:EmailAddress?, Contacts:EmailAddress[], Receipts:Receipt[]'
    Invoke-Dotnet $StratumDll valueobject add Money --props 'Currency:string, Amount:decimal' --path $clean
    Invoke-Dotnet $StratumDll add entity Offer --path $clean --props 'Title:string, Cost:Money, Extra:Money?'
    Invoke-Dotnet $StratumDll entity operation add Offer Reprice --params 'Cost:Money' --path $clean
    $voTypes = Get-Content (Join-Path $rf 'Types.g.cs') -Raw
    $walletConfig = Get-Content (Join-Path $rf 'Wallets\WalletConfiguration.g.cs') -Raw
    $voOk = $voTypes -like '*public sealed partial record Money*' -and $voTypes -like '*Money.Currency has an invalid format.*' -and $voTypes -notlike '*record EmailAddressContract*' `
        -and (Test-Path (Join-Path $rf 'ValueObjects\Money.cs')) -and (Test-Path (Join-Path $clean 'src\Catalog.Domain\ValueObjects\Money.cs')) `
        -and $walletConfig -like '*ComplexProperty(e => e.Credit*' -and $walletConfig -like '*ComplexCollection(e => e.Prices*' `
        -and $walletConfig -like '*HasConversion(v => v!.Value, v => new EmailAddress(v))*' `
        -and $walletConfig -like '*items.Property(i => i.Amount).HasConversion(*' -and $walletConfig -like '*Deserialize<Money>*' `
        -and $walletConfig -like '*items.Property(i => i.Mail).HasConversion(v => v!.Value, v => new EmailAddress(v))*' `
        -and $voTypes -like '*MoneyContract Amount,*' -and $voTypes -like '*Tip = Tip?.ToItem(),*' `
        -and (Get-Content (Join-Path $rf 'Wallets\WalletContracts.g.cs') -Raw) -like '*IReadOnlyList<string> Contacts*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Offers\OfferConfiguration.g.cs') -Raw) -like '*ComplexProperty(e => e.Cost*'
    $null = Get-DotnetOutput $StratumDll valueobject add Bad --props 'Value:string?' --path $full   # expected to fail: a single value is required
    if ($voOk -and $LASTEXITCODE -ne 0) { Pass 'value objects: partial records valid from their constructor, complex types (one, optional, JSON list), single-value as a column' } else { Fail 'value objects' }
    # Validation rules (stratum rule): length, format, pattern and range, in the API (400), the domain, the column and the tests.
    Invoke-Dotnet $StratumDll rule set Supplier.Name --min-length 2 --max-length 80 --path $full
    Invoke-Dotnet $StratumDll rule set Product.Stock --min 0 --max 10000 --path $full
    Invoke-Dotnet $StratumDll rule set PostalAddress.Zip --pattern '^[0-9]{5}$' --example 28001 --path $full
    Invoke-Dotnet $StratumDll rule set Category.Title --max-length 60 --format email --path $clean
    Invoke-Dotnet $StratumDll rule set Product.Price --min 0.01 --max 99999.99 --path $clean
    $rulesOk = (Get-Content (Join-Path $rf 'Suppliers\SupplierContracts.g.cs') -Raw) -like '*`[property: Required, MinLength(2), MaxLength(80)`] string Name*' `
        -and (Get-Content (Join-Path $rf 'Suppliers\SupplierConfiguration.g.cs') -Raw) -like '*HasMaxLength(80)*' `
        -and (Get-Content (Join-Path $rf 'Products\ProductContracts.g.cs') -Raw) -like '*Range(typeof(int), "0", "10000"*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Features\Types.g.cs') -Raw) -like '*RegularExpression(@"^`[0-9`]{5}$")*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Categories\CategoryConfiguration.g.cs') -Raw) -like '*HasMaxLength(60)*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Domain\Categories\Category.g.cs') -Raw) -like '*EmailAddressAttribute().IsValid*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Domain\Products\Product.g.cs') -Raw) -like '*is < 0.01m or > 99999.99m*' `
        -and ((Get-DotnetOutput $StratumDll rule list --path $full) -join "`n") -like '*Supplier.Name*2*80*'
    $null = Get-DotnetOutput $StratumDll rule set Supplier.Name --pattern '^[A-Z]+$' --path $full   # expected to fail: a pattern needs an example
    $patternFailed = $LASTEXITCODE -ne 0
    $null = Get-DotnetOutput $StratumDll rule set Product.Stock --min-length 3 --path $full   # expected to fail: length on a number
    if ($rulesOk -and $patternFailed -and $LASTEXITCODE -ne 0) { Pass 'validation rules: attributes (400), domain guards, column length, samples; bad rules rejected' } else { Fail 'validation rules' }
    # Lists: ?sort=field|-field and ?search=text (vertical: ListOptions; clean-ddd: the Lister of Infrastructure).
    $listOptions = Get-Content (Join-Path $rf 'Suppliers\SupplierListOptions.g.cs') -Raw
    $listOk = $listOptions -like '*SortFields { get; } = `["name", "createdAt", "updatedAt"`]*' -and $listOptions -like '*rows.Where(e => e.Name.ToLower().Contains(term))*' `
        -and (Get-Content (Join-Path $rf 'Suppliers\SupplierEndpoints.g.cs') -Raw) -like '*SupplierListOptions.Problems(sort, search)*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Products\ProductLister.g.cs') -Raw) -like '*"-price" => rows.OrderByDescending(e => e.Price)*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\RepositoryRegistration.g.cs') -Raw) -like '*IProductLister, global::Catalog.Infrastructure.Persistence.Products.ProductLister*' `
        -and (Get-Content (Join-Path $full 'tests\Orders.Api.Tests\Features\SupplierEndpointsTests.g.cs') -Raw) -like '*ListSearchesAndSorts*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Orders.Api.http') -Raw) -like '*search=sample&sort=name*'
    if ($listOk) { Pass 'lists: sort (-field descending) and search in text fields, 400 for an unknown field' } else { Fail 'lists: sort and search' }
    # Operations on lists (clean-ddd): one item or a list of items as parameters, with a head start for the rule.
    Invoke-Dotnet $StratumDll entity operation add Bundle AddLine --params 'Line:BundleLine' --path $clean
    Invoke-Dotnet $StratumDll entity operation add Bundle ReplaceLines --params 'Lines:BundleLine[]' --path $clean
    $opsOk = (Get-Content (Join-Path $clean 'src\Catalog.Domain\Bundles\Bundle.AddLine.cs') -Raw) -like '*Lines.Add(line);*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Domain\Bundles\Bundle.ReplaceLines.cs') -Raw) -like '*Lines = `[.. lines`];*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Domain\Bundles\BundleOperations.g.cs') -Raw) -like '*record BundleLineAdded(Guid BundleId, BundleLine Line)*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Api\Features\Bundles\BundleOperationEndpoints.g.cs') -Raw) -like '*`[property: Required`] BundleLineContract Line*'
    if ($opsOk) { Pass 'operations on lists: AddLine(Line:BundleLine) -> BundleLineAdded, with the rule started' } else { Fail 'operations on lists' }
    # Best practices of dotnet/skills (dotnet-webapi, test-anti-patterns) and instructions for coding agents.
    $bpOk = (Get-Content (Join-Path $full 'src\Orders.Api\Features\Shipments\ShipmentEndpoints.g.cs') -Raw) -like '*.WithSummary("Create a Shipment")*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Orders.Api.csproj') -Raw) -like '*<GenerateDocumentationFile>true</GenerateDocumentationFile>*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Program.cs') -Raw) -like '*JsonNumberHandling.Strict*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Features\Types.g.cs') -Raw) -like '*public sealed record ShipmentLineContract(*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Api\Features\Bundles\BundleContracts.g.cs') -Raw) -like '*IReadOnlyList<BundleLineContract> Lines*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Orders.Api.http') -Raw) -like '*# @name createShipment*' `
        -and (Get-Content (Join-Path $full 'tests\Orders.Api.Tests\Features\ShipmentEndpointsTests.g.cs') -Raw) -like '*UpdateReplacesTheData*' `
        -and (Get-Content (Join-Path $clean 'AGENTS.md') -Raw) -like '*Never edit them*' -and (Get-Content (Join-Path $clean 'CLAUDE.md') -Raw) -like '*@AGENTS.md*'
    if ($bpOk) { Pass 'best practices: OpenAPI metadata, strict JSON, item contracts, .http, focused tests, AGENTS.md' } else { Fail 'best practices' }
    if ((Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\CatalogDbContext.g.cs') -Raw) -like '*Tag*') { Fail 'Tag still in DbContext' }
    Pass 'entity remove deletes its files and registrations'
    # An entity from Stratum < 0.10 (no "layout" in stratum.json) is read-only until converted.
    $defPath = Join-Path $full 'stratum.json'
    $def = Get-Content $defPath -Raw | ConvertFrom-Json
    foreach ($e in $def.entities) { if ($e.name -eq 'Category') { $e.PSObject.Properties.Remove('layout') } }
    [System.IO.File]::WriteAllText($defPath, ($def | ConvertTo-Json -Depth 10))
    $out = Get-DotnetOutput $StratumDll entity update Category --path $full --props 'Title:string'
    if ($LASTEXITCODE -eq 0) { Fail 'legacy entity edited without converting' }
    $out = Get-DotnetOutput $StratumDll entity convert Category --path $full --dry-run
    if ($out -notlike '*(archivo tuyo)*') { $out | Out-String -Width 400 | Write-Host; Fail 'entity convert --dry-run' }
    Invoke-Dotnet $StratumDll entity convert Category --path $full
    Invoke-Dotnet $StratumDll entity update Category --path $full --props 'Title:string, Position:int?, Color:string?'
    Pass 'legacy entity: blocked, converted (shows user files), then editable'

    Step 'Features on/off in an existing service (stratum feature)'
    $fs = Join-Path $Work 'features'
    Invoke-Dotnet $StratumDll new Shop -o $fs --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Product --path $fs --props 'Name:string'
    Invoke-Dotnet $StratumDll feature off docker openApi --path $fs
    $apiProj = Join-Path $fs 'src\Shop.Api\Shop.Api.csproj'
    $wiring = Join-Path $fs 'src\Shop.Api\StratumWiring.g.cs'
    if (-not (Test-Path (Join-Path $fs 'Dockerfile')) -and (Get-Content $apiProj -Raw) -notlike '*Scalar.AspNetCore*' -and (Get-Content $wiring -Raw) -notlike '*Scalar.AspNetCore*' -and (Get-Content (Join-Path $fs 'src\Shop.Api\Program.cs') -Raw) -like '*AddStratumWiring()*') {
        Pass 'feature off removes its files, packages and wiring (Program.cs untouched)'
    } else { Fail 'feature off' }
    Invoke-Dotnet $StratumDll feature on docker openApi --path $fs
    if ((Test-Path (Join-Path $fs 'Dockerfile')) -and (Get-Content $apiProj -Raw) -like '*Include="Scalar.AspNetCore"*' -and (Get-Content $wiring -Raw) -like '*MapScalarApiReference*') {
        Pass 'feature on brings them back'
    } else { Fail 'feature on' }
    $w = Get-Content $wiring -Raw
    [System.IO.File]::WriteAllText($wiring, $w.Replace('builder.AddFeatures();', 'builder.AddFeatures(); // tweak'))
    $out = Get-DotnetOutput $StratumDll feature on auth --path $fs --dry-run
    if ($out -like '*Has editado a mano*') { Pass 'a hand-edited .g.cs is detected before overwriting it' } else { $out | Out-String -Width 400 | Write-Host; Fail 'hand-edit detection' }
    Invoke-Dotnet $StratumDll feature on auth --path $fs
    $lp = Join-Path $Work 'legacy-program'
    Copy-Item -Recurse $fs $lp
    $legacyProgram = @'
using Shop.Api;
using Shop.Api.Endpoints;
using Shop.Api.Features;
using Stratum.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddStratumServiceDefaults();
builder.Services.AddValidatedOptions<ServiceOptions>(ServiceOptions.SectionName);
builder.Services.AddValidation();
builder.AddFeatures();
var app = builder.Build();
app.UseStratumServiceDefaults();
app.MapStratumDefaultEndpoints();
var v1 = app.MapGroup("/api/v1");
v1.MapPingEndpoints();
v1.MapFeatures();
await app.RunAsync().ConfigureAwait(false);
'@
    Set-Content -Path (Join-Path $lp 'src\Shop.Api\Program.cs') -Value $legacyProgram -Encoding UTF8
    $out = Get-DotnetOutput $StratumDll feature off docker --path $lp
    if ($LASTEXITCODE -eq 0) { Fail 'features changed with a Program.cs from before 0.12' }
    Invoke-Dotnet $StratumDll feature convert --path $lp
    if ((Get-Content (Join-Path $lp 'src\Shop.Api\Program.cs') -Raw) -notlike '*AddStratumWiring()*') { Fail 'feature convert' }
    Invoke-Dotnet $StratumDll feature off docker --path $lp
    Pass 'Program.cs from before 0.12: blocked, converted, then editable'

    Step 'Cache (stratum cache)'
    $full = Join-Path $Work 'full'
    Invoke-Dotnet $StratumDll feature on mcp --path $full   # the MCP tools call the cached endpoints too (built at the end)
    Invoke-Dotnet $StratumDll cache on --path $full
    Invoke-Dotnet $StratumDll cache on --path $clean
    $fullWiring = Get-Content (Join-Path $full 'src\Orders.Api\StratumWiring.g.cs') -Raw
    $productEndpoints = Get-Content (Join-Path $full 'src\Orders.Api\Features\Products\ProductEndpoints.g.cs') -Raw
    $cleanWiring = Get-Content (Join-Path $clean 'src\Catalog.Api\StratumWiring.g.cs') -Raw
    if ((Get-Content (Join-Path $full 'stratum.json') -Raw) -like '*"cache": true*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Orders.Api.csproj') -Raw) -like '*Include="StratumKit.ServiceDefaults.Caching"*' `
        -and $fullWiring -like '*AddStratumCaching("orders")*' -and $fullWiring -like '*addInterceptors: true, typeof(global::Orders.Api.Features.Products.Product)*' `
        -and $productEndpoints -like '*cache.GetOrCreateAsync<Product, ProductResponse?>*' -and $productEndpoints -like '*cache.InvalidateDeletedAsync<Product>(db, CancellationToken.None)*' `
        -and $cleanWiring -like '*addInterceptors: false, typeof(global::Catalog.Domain.Products.Product)*' `
        -and (Get-Content (Join-Path $full 'src\Orders.Api\Features\Products\ProductMcpTools.g.cs') -Raw) -like '*await Get(id, db, cache, cancellationToken)*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Api\Features\Products\ProductMcpTools.g.cs') -Raw) -like '*await List(handler, cache, page*') {
        Pass 'cache on: package, wiring (entities, interceptors), cached GET and lists, invalidation after ExecuteDelete'
    } else { Fail 'cache on' }
    Invoke-Dotnet $StratumDll cache off --entity Category --path $full
    $status = (Get-DotnetOutput $StratumDll cache --path $full | Out-String)
    if ($status.Contains('[x] Product') -and $status.Contains('[ ] Category') -and (Get-Content (Join-Path $full 'src\Orders.Api\StratumWiring.g.cs') -Raw) -notlike '*Categories.Category)*') {
        Pass 'cache off --entity: that entity reads from the database'
    } else { $status | Out-String -Width 400 | Write-Host; Fail 'cache off --entity' }
    Invoke-Dotnet $StratumDll cache on --entity Category --path $full
    if ((Get-Content (Join-Path $full 'src\Orders.Api\StratumWiring.g.cs') -Raw) -like '*Categories.Category)*') { Pass 'cache on --entity adds it back' } else { Fail 'cache on --entity' }

    Step 'Messaging (stratum messaging / stratum events)'
    # Messaging follows usage: publishing turns it on (no order to remember).
    $out = Get-DotnetOutput $StratumDll events on Product --path $fs
    if ($LASTEXITCODE -eq 0 -and $out -like '*Shop con kafka*') { Pass 'events on without messaging turns messaging on' } else { Fail "events on: $out" }
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path $fs
    $wiringCode = Get-Content $wiring -Raw
    $devSettings = Join-Path $fs 'src\Shop.Api\appsettings.Development.json'
    if ($wiringCode -like '*UseKafka(builder.Configuration)*' -and $wiringCode -like '*UseEntityFramework<ShopDbContext>*' -and (Get-Content $apiProj -Raw) -like '*Include="StratumKit.Messaging.Kafka"*' -and (Get-Content $devSettings -Raw) -like '*"kafka": "localhost:9092"*' -and (Get-Content (Join-Path $fs 'src\Shop.Api\Data\MessagingConfiguration.g.cs') -Raw) -like '*MessagingModel.ConfigureOutbox*') {
        Pass 'messaging on: Kafka, outbox/inbox tables, packages and connection string'
        if ((Get-Content (Join-Path $fs 'src\Shop.Api\Data\MessagingConfiguration.g.cs') -Raw) -like '*MessagingModel.ConfigureReceived*' -and (Get-Content $wiring -Raw) -like '*app.MapStratumMessagingDiagnostics()*') {
            Pass 'event traces: msg_received journal and GET /_stratum/messaging (Development)'
        } else { Fail 'event traces wiring' }
    } else { Fail 'messaging on' }
    Get-Content $devSettings -Raw | ConvertFrom-Json | Out-Null
    if ((Get-Content (Join-Path $fs 'src\Shop.Api\IntegrationEvents\ProductIntegrationEvents.g.cs') -Raw) -like '*IntegrationEvent("shop.product-created")*' -and (Get-Content (Join-Path $fs 'src\Shop.Api\Features\Products\ProductEndpoints.g.cs') -Raw) -like '*PublishAsync(new ProductCreated*') {
        Pass 'vertical slice: Product events published from the endpoints (outbox)'
    } else { Fail 'events on (vertical)' }
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path $clean
    Invoke-Dotnet $StratumDll events on Product Bundle --path $clean
    if ((Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Products\ProductIntegrationEventsMapper.g.cs') -Raw) -like '*ProductIntegrationEventsMapper : IIntegrationEventMapper*' -and (Get-Content (Join-Path $clean 'src\Catalog.Application\IntegrationEvents\ProductIntegrationEvents.g.cs') -Raw) -like '*IntegrationEvent("catalog.product-created")*') {
        Pass 'clean + DDD: domain events mapped to integration events'
    } else { Fail 'events on (clean)' }

    Invoke-Dotnet $StratumDll subscribe $fs Product --path $clean
    Invoke-Dotnet $StratumDll subscribe $clean Product.Created --path $fs
    Invoke-Dotnet $StratumDll subscribe $clean Bundle.Updated --path $fs
    # A published operation: its own integration event (ProductReclassified) besides ProductUpdated.
    Invoke-Dotnet $StratumDll entity operation publish Product Reclassify --path $clean
    Invoke-Dotnet $StratumDll subscribe $clean Product.Reclassified --path $fs
    $mapper = Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Products\ProductIntegrationEventsMapper.g.cs') -Raw
    $mapOut = Get-DotnetOutput $StratumDll events map --path $Work
    if ((Get-Content (Join-Path $clean 'src\Catalog.Application\IntegrationEvents\ProductIntegrationEvents.g.cs') -Raw) -like '*IntegrationEvent("catalog.product-reclassified")*' `
        -and $mapper -like '*(ProductReclassified operation, Product entity) => `[new Integration.ProductUpdated(*' -and $mapper -like '*new Integration.ProductReclassified(entity.Id*' `
        -and (Get-Content (Join-Path $fs 'src\Shop.Api\IntegrationEvents\Catalog\ProductReclassified.g.cs') -Raw) -like '*string Line) : IntegrationEvent*' `
        -and $mapOut -match 'catalog\.product-reclassified .*Shop') {
        Pass 'published operation: ProductReclassified with its own topic, subscribable'
    } else { $mapOut | Out-String -Width 400 | Write-Host; Fail 'published operation' }
    $bundleContract = Get-Content (Join-Path $fs 'src\Shop.Api\IntegrationEvents\Catalog\BundleUpdated.g.cs') -Raw
    if ($bundleContract -like '*IReadOnlyList<BundleUpdated.BundleLine> Lines*' -and $bundleContract -like '*public sealed record BundleLine(string Sku, decimal Price, string Line);*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Bundles\BundleIntegrationEventsMapper.g.cs') -Raw) -like '*new Integration.BundleUpdated.BundleLine(i.Sku, i.Price, i.Line.ToString())*') {
        Pass 'events with lists: the item records travel inside the contract'
    } else { Fail 'events with lists' }
    if ((Get-Content (Join-Path $clean 'src\Catalog.Application\IntegrationEvents\Shop\ProductDeleted.g.cs') -Raw) -like '*IntegrationEvent("shop.product-deleted")*' -and (Get-Content (Join-Path $clean 'src\Catalog.Application\Events\Shop\ProductCreatedHandler.cs') -Raw) -like '*IIntegrationEventHandler<ProductCreated>*' -and (Get-Content (Join-Path $fs 'src\Shop.Api\IntegrationEvents\Catalog\ProductCreated.g.cs') -Raw) -like '*IntegrationEvent("catalog.product-created")*' -and (Get-Content (Join-Path $fs 'src\Shop.Api\Events\Catalog\ProductCreatedHandler.cs') -Raw) -like '*IIntegrationEventHandler<ProductCreated>*') {
        Pass 'subscribe: contract copied and handler created (both architectures)'
    } else { Fail 'subscribe' }
    $out = Get-DotnetOutput $StratumDll events map --path $Work
    if ($out -match 'shop\.product-created .*-> Catalog' -or $out -match 'shop\.product-created .*Catalog') { Pass 'events map shows who publishes and who listens' } else { $out | Out-String -Width 400 | Write-Host; Fail 'events map' }
    # A change that breaks what another service listens to: the plan says so first.
    $breakPlan = Get-DotnetOutput $StratumDll entity update Product --path $fs --props 'Title:string' --dry-run
    if ($breakPlan -like '*ROMPE EVENTOS QUE ESCUCHAN CATALOG*' -and $breakPlan -like '*ProductCreated deja de llevar Name*') { Pass "a change that breaks a consumer's event is flagged in the plan" } else { $breakPlan | Out-String -Width 400 | Write-Host; Fail 'breaking change not flagged' }
    Invoke-Dotnet $StratumDll entity update Product --path $fs --props 'Name:string, Sku:string?' --no-consumers
    $check = Get-DotnetOutput $StratumDll events check --path $Work
    if ($check -like '*ProductCreated lleva tambi*n Sku: Catalog lo ignora*') { Pass 'events check: a consumer left behind (compatible: data it does not take yet)' } else { $check | Out-String -Width 400 | Write-Host; Fail 'events check (compatible)' }
    Invoke-Dotnet $StratumDll entity update Product --path $fs --props 'Title:string, Sku:string?' --no-consumers
    $check = Get-DotnetOutput $StratumDll events check --path $Work
    if ($LASTEXITCODE -eq 1 -and $check -like '*ProductCreated ya no lleva Name, que Catalog usa*') { Pass 'events check: what breaks, exit code 1 (for CI)' } else { $check | Out-String -Width 400 | Write-Host; Fail 'events check (breaking)' }
    # Compatibility over time (0.82), against the deployed release in git (a tag here): the events still in the broker, the
    # services of that release while the deploy rolls, and its code on the migrated database (a rollback).
    $rel = Join-Path $Work 'release'
    New-Item -ItemType Directory -Path $rel -Force | Out-Null
    Invoke-Dotnet $StratumDll new Catalog -o (Join-Path $rel 'catalog')
    Invoke-Dotnet $StratumDll add entity Product --props 'Name:string, Price:decimal' --db postgres --path (Join-Path $rel 'catalog')
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path (Join-Path $rel 'catalog')
    Invoke-Dotnet $StratumDll events on Product --path (Join-Path $rel 'catalog')
    Invoke-Dotnet $StratumDll new Orders -o (Join-Path $rel 'orders')
    Invoke-Dotnet $StratumDll add entity Order --props 'Number:string' --db postgres --path (Join-Path $rel 'orders')
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path (Join-Path $rel 'orders')
    Invoke-Dotnet $StratumDll subscribe (Join-Path $rel 'catalog') Product.Created --path (Join-Path $rel 'orders')
    & git -C $rel init -q
    & git -C $rel add -A
    & git -C $rel -c user.name=smoke -c user.email=smoke@example.com commit -q -m v1
    & git -C $rel tag v1
    Invoke-Dotnet $StratumDll entity update Product --props 'Name:string, Sku:string' --path (Join-Path $rel 'catalog')   # Orders follows: Sku required, Price gone
    $relMigrations = Join-Path $rel 'orders\src\Orders.Api\Migrations'
    New-Item -ItemType Directory -Path $relMigrations -Force | Out-Null
    Set-Content -Path (Join-Path $relMigrations '20260201000000_RenameNumber.cs') -Encoding UTF8 -Value @'
public partial class RenameNumber : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameColumn(
            name: "Number",
            table: "orders",
            newName: "Code");

        migrationBuilder.AddColumn<string>(
            name: "Notes",
            table: "orders",
            type: "text",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
'@
    $relEvents = Get-DotnetOutput $StratumDll events check --against v1 --path $rel
    $relCode = $LASTEXITCODE
    $relMig = Get-DotnetOutput $StratumDll migration check --against v1 --path $rel
    $relMCode = $LASTEXITCODE
    $relNone = Get-DotnetOutput $StratumDll migration check --against v1 --path (Join-Path $rel 'catalog')
    $relNCode = $LASTEXITCODE
    if ($relCode -eq 1 -and "$relEvents" -like '*no llevan Sku, que Orders espera siempre*' -and "$relEvents" -like '*Orders de la versi*n de v1 (mientras se despliega, o si vuelves atr*s) espera Price en ProductCreated*' `
        -and $relMCode -eq 1 -and "$relMig" -like '*renombra orders.Number a Code*' -and "$relMig" -notlike '*Notes*' `
        -and $relNCode -eq 0 -and "$relNone" -like '*Ninguna migraci*n nueva desde v1*') {
        Pass 'against the deployed release: old events in the broker, the old consumers, and a rollback onto the migrated database'
    } else { "$relEvents"; "$relMig"; "$relNone"; Fail 'release compatibility (--against)' }
    # Git hooks (0.83): after a merge that leaves the generated code not matching its models (git merges line by line,
    # without a conflict), post-merge regenerates it; pre-push stops a push the CI would reject. The hooks (sh, from Git
    # for Windows) call "stratum": here a shim to this build, first in the PATH.
    $hk = Join-Path $Work 'hooks'
    $shimDir = Join-Path $Work 'bin'
    New-Item -ItemType Directory -Path $hk, $shimDir -Force | Out-Null
    $dll = (Resolve-Path $StratumDll).Path.Replace('\', '/')
    [System.IO.File]::WriteAllText((Join-Path $shimDir 'stratum'), "#!/bin/sh`nexec dotnet `"$dll`" `"`$@`"`n")
    Invoke-Dotnet $StratumDll new Orders -o (Join-Path $hk 'orders')
    Invoke-Dotnet $StratumDll add entity Order --props 'Number:string' --db postgres --path (Join-Path $hk 'orders')
    & git -C $hk init -q -b main
    & git -C $hk add -A
    & git -C $hk -c user.name=smoke -c user.email=smoke@example.com commit -q -m base
    $hkInstall = Get-DotnetOutput $StratumDll github hooks --path $hk
    & git -C $hk -c user.name=smoke -c user.email=smoke@example.com commit -q -m hooks
    & git -C $hk checkout -q -b by-hand
    $hkModel = Join-Path $hk 'orders\stratum.json'
    $hkText = [System.IO.File]::ReadAllText($hkModel)
    $hkText = ([regex]'"properties": \[').Replace($hkText, '"properties": [ { "name": "Notes", "type": "string", "nullable": true },', 1)
    [System.IO.File]::WriteAllText($hkModel, $hkText)
    & git -C $hk -c user.name=smoke -c user.email=smoke@example.com commit -q -am 'model changed without regenerating'
    & git -C $hk init -q --bare (Join-Path $Work 'hooks-remote.git')
    & git -C $hk remote add origin (Join-Path $Work 'hooks-remote.git')
    $savedPath = $env:PATH
    $env:PATH = "$shimDir;$env:PATH"
    $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'   # git and the hooks write to stderr
    try {
        $hkPush = (& git -C $hk push origin by-hand 2>&1 | ForEach-Object { "$_" }) -join "`n"
        $hkPCode = $LASTEXITCODE
        & git -C $hk checkout -q main 2>&1 | Out-Null
        $hkMerge = (& git -C $hk -c user.name=smoke -c user.email=smoke@example.com merge by-hand 2>&1 | ForEach-Object { "$_" }) -join "`n"
    } finally { $env:PATH = $savedPath; $ErrorActionPreference = $eap }
    $hkAfter = Get-DotnetOutput $StratumDll verify --path $hk
    $hkVCode = $LASTEXITCODE
    if ("$hkInstall" -like '*git usa .githooks (core.hooksPath)*' -and (& git -C $hk config core.hooksPath) -eq '.githooks' `
        -and (& git -C $hk ls-files -s .githooks/post-merge) -like '100755*' `
        -and $hkPCode -ne 0 -and $hkPush -like '*paro el push*' `
        -and $hkMerge -like '*archivo(s) regenerados*' -and $hkVCode -eq 0) {
        Pass "git hooks: a merge regenerates what doesn't match its models; a push the CI would reject stops"
    } else { "$hkInstall"; $hkPush; $hkMerge; "$hkAfter"; Fail 'git hooks' }
    Invoke-Dotnet $StratumDll entity update Product --path $fs --props 'Name:string, Sku:string?' --no-consumers
    $out = Get-DotnetOutput $StratumDll events map --path $Work
    $sync = Get-DotnetOutput $StratumDll subscribe --sync --path $clean
    if ($out -like '*ha cambiado los datos de ProductCreated*' -and $sync -like '*IntegrationEvents/Shop/ProductCreated.g.cs*' -and (Get-Content (Join-Path $clean 'src\Catalog.Application\IntegrationEvents\Shop\ProductCreated.g.cs') -Raw) -like '*string? Sku*') {
        Pass 'a changed contract is detected and --sync copies it again'
    } else { Fail 'subscribe --sync' }
    Invoke-Dotnet $StratumDll events off Product --path $fs
    Invoke-Dotnet $StratumDll subscribe --sync --prune --path $clean
    if (-not (Test-Path (Join-Path $clean 'src\Catalog.Application\IntegrationEvents\Shop')) -and (Get-Content (Join-Path $clean 'stratum.json') -Raw) -notlike '*"service": "Shop"*') {
        Pass '--prune drops subscriptions to events no longer published'
    } else { Fail 'subscribe --prune' }
    Invoke-Dotnet $StratumDll events on Product --path $fs
    # Replicas: a local copy of another service's entity, kept up to date with its Created/Updated/Deleted events.
    Invoke-Dotnet $StratumDll replica add $fs Product --fields 'Name' --path $clean
    Invoke-Dotnet $StratumDll replica add $clean Product --path $fs
    $store = Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Replicas\Shop\ProductReplicaStore.g.cs') -Raw
    $replicaOk = $store -like '*IIntegrationEventHandler<ProductDeleted>*' -and $store -like '*builder.ToTable("replica_products")*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Application\Replicas\Shop\ProductReplica.g.cs') -Raw) -like '*public interface IProductReplicas*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\RepositoryRegistration.g.cs') -Raw) -like '*IProductReplicas, global::Catalog.Infrastructure.Persistence.Replicas.Shop.ProductReplicaStore*' `
        -and (Get-Content (Join-Path $fs 'src\Shop.Api\Replicas\Catalog\ProductReplicaHandler.g.cs') -Raw) -like '*replica.LastEventAt > occurredAt*' `
        -and (Get-Content (Join-Path $fs 'src\Shop.Api\Data\ShopDbContext.g.cs') -Raw) -like '*DbSet<global::Shop.Api.Replicas.Catalog.ProductReplica> ProductReplicas*' `
        -and -not (Test-Path (Join-Path $fs 'src\Shop.Api\Events\Catalog\ProductUpdatedHandler.cs')) -and (Test-Path (Join-Path $fs 'src\Shop.Api\Events\Catalog\ProductCreatedHandler.cs')) `
        -and ((Get-DotnetOutput $StratumDll replica list --path $fs) -join "`n") -like '*Catalog.Product*'
    $null = Get-DotnetOutput $StratumDll replica add $fs Product --fields 'Nope' --path $full   # expected to fail
    $badFieldFailed = $LASTEXITCODE -ne 0
    Invoke-Dotnet $StratumDll unsubscribe Catalog Product.Created --path $fs
    $keptForReplica = (Get-Content (Join-Path $fs 'stratum.json') -Raw) -like '*"handler": false*'
    Invoke-Dotnet $StratumDll subscribe $clean Product.Created --path $fs
    if ($replicaOk -and $badFieldFailed -and $keptForReplica) { Pass 'replicas: table, handler of Created/Updated/Deleted, reader in clean-ddd; your handlers stay apart' } else { Fail 'replicas' }
    $loaderOk = (Get-Content (Join-Path $fs 'src\Shop.Api\Replicas\Catalog\ProductReplicaLoader.g.cs') -Raw) -like '*protected override string Route => "products";*' `
        -and (Get-Content (Join-Path $fs 'src\Shop.Api\Replicas\ReplicaLoading.g.cs') -Raw) -like '*services.AddHostedService(sp => sp.GetRequiredService<global::Shop.Api.Replicas.Catalog.ProductReplicaLoader>());*' `
        -and (Get-Content (Join-Path $fs 'src\Shop.Api\StratumWiring.g.cs') -Raw) -like '*builder.Services.AddReplicaLoading();*' `
        -and (Get-Content (Join-Path $fs 'src\Shop.Api\StratumWiring.g.cs') -Raw) -like '*app.MapReplicaLoading()*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Replicas\Shop\ProductReplicaLoader.g.cs') -Raw) -like '*class ProductReplicaLoader*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Replicas\ReplicaLoading.g.cs') -Raw) -like '*global::Catalog.Infrastructure.Persistence.Replicas.Shop.ProductReplicaLoader*'
    if ($loaderOk) { Pass "replicas: initial load from the publisher's API (hosted service + Development endpoint)" } else { Fail 'replica initial load' }
    # Contract changes: the publisher is warned about the services that listen (field retyped, event no longer published).
    $contract = (Get-DotnetOutput $StratumDll entity update Product --props 'Title:string, Price:string, Stock:int, Size:Dimensions?' --path $clean --dry-run) -join "`n"
    $contractOff = (Get-DotnetOutput $StratumDll events off Product --path $clean --dry-run) -join "`n"
    $compatible = (Get-DotnetOutput $StratumDll entity update Product --props 'Title:string, Price:decimal, Stock:int, Size:Dimensions?, Color:string?' --path $clean --dry-run) -join "`n"
    if ($contract -like '*Shop*ProductCreated.Price*decimal*string*' -and $contractOff -like '*ProductUpdated*Shop*' -and $contractOff -like '*subscribe --sync --prune*Shop*' -and $compatible -like '*Shop*') {
        Pass 'contract changes: the publisher is warned about what breaks in the services that listen'
    } else { Fail 'contract changes' }
    $followed = (Get-DotnetOutput $StratumDll entity update Product --props 'Title:string, Price:string, Stock:int, Size:Dimensions?' --path $clean --dry-run) -join "`n"
    if ($followed -like '*Shop (escucha estos eventos)*' -and $followed -like '*se actualiza tambi?n al aplicar*' -and $followed -like '*Price cambia de tipo*') {
        Pass 'contract changes: the services that listen are updated with it (shown in the plan)'
    } else { $followed | Out-String -Width 400 | Write-Host; Fail 'contract changes followed' }
    # References to replicas (0.80): an id of another service's entity, checked against the replica (400 / 422), in the
    # entity and inside its items; the tests' factory puts one row in each replica (TestReplicas).
    Invoke-Dotnet $StratumDll events on Manual --path $clean
    Invoke-Dotnet $StratumDll replica add $clean Manual --fields 'Title' --path $fs
    Invoke-Dotnet $StratumDll type add Pick --props 'ManualId:Manual, Note:string?' --path $fs
    Invoke-Dotnet $StratumDll add entity Basket --props 'Label:string, ManualId:Manual?, Picks:Pick[]' --path $fs
    Invoke-Dotnet $StratumDll add entity Coupon --props 'Code:string' --path $fs
    Invoke-Dotnet $StratumDll events on Coupon --path $fs
    Invoke-Dotnet $StratumDll replica add $fs Coupon --fields 'Code' --path $clean
    Invoke-Dotnet $StratumDll type add VoucherUse --props 'CouponId:Coupon, Times:int' --path $clean
    Invoke-Dotnet $StratumDll add entity Voucher --props 'Name:string, CouponId:Coupon, Uses:VoucherUse[]' --path $clean
    $rrList = (Get-DotnetOutput $StratumDll add entity Bad --props 'ManualIds:Manual[]' --path $fs) -join "`n"
    $rrRemove = (Get-DotnetOutput $StratumDll replica remove Catalog.Manual --path $fs) -join "`n"
    $shop = Get-Content (Join-Path $fs 'stratum.json') -Raw | ConvertFrom-Json
    $basket = @($shop.entities | Where-Object { $_.name -eq 'Basket' })[0]
    $pick = @($shop.types | Where-Object { $_.name -eq 'Pick' })[0]
    $fse = Get-Content (Join-Path $fs 'src\Shop.Api\Features\Baskets\BasketEndpoints.g.cs') -Raw
    $fsf = Get-Content (Join-Path $fs 'tests\Shop.Api.Tests\ApiFactory.g.cs') -Raw
    $cvi = Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Vouchers\VoucherIntegrity.g.cs') -Raw
    $rrOk = @($basket.properties | Where-Object { $_.name -eq 'ManualId' -and $_.replicaOf -eq 'Manual' -and -not $_.references }).Count -eq 1 `
        -and @($pick.properties | Where-Object { $_.name -eq 'ManualId' -and $_.replicaOf -eq 'Manual' }).Count -eq 1 `
        -and $fse.Contains('request.ManualId is { } manualIdValue && !await db.ManualReplicas.AnyAsync(e => e.Id == manualIdValue, cancellationToken)') `
        -and $fse.Contains('(request.Picks?.Select(item => (Guid?)item.ManualId) ?? []).OfType<Guid>().Distinct().ToList()') `
        -and $fsf.Contains('public static readonly Guid Manual = new(') `
        -and $fsf.Contains('db.ManualReplicas.Add(new global::Shop.Api.Replicas.Catalog.ManualReplica { Id = TestReplicas.Manual') `
        -and (Get-Content (Join-Path $fs 'tests\Shop.Api.Tests\Features\BasketEndpointsTests.g.cs') -Raw).Contains('ManualId: TestReplicas.Manual') `
        -and $cvi.Contains('MissingReferenceAsync(Guid couponId, IReadOnlyCollection<Guid> usesCouponId, CancellationToken cancellationToken)') `
        -and $cvi.Contains('db.CouponReplicas.Where(e => usesCouponIdIds.Contains(e.Id))') `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Application\Vouchers\VoucherCommands.g.cs') -Raw).Contains('MissingReferenceAsync(command.CouponId, command.Uses.Select(item => (Guid?)item.CouponId)') `
        -and $rrList -like '*una lista de ids de una r?plica*' -and $rrRemove -like '*apunta a la r?plica de Manual*'
    if ($rrOk) {
        Pass 'references to replicas: checked against the replica (entity and items), no foreign key, test rows in TestReplicas'
    } else { Write-Host $rrList; Write-Host $rrRemove; Fail 'references to replicas' }
    # Adjustable test data (0.81): the generated tests pass every request through AdjustSample (yours, optional) and call
    # ApiFactory.SeedTestData (yours, optional) before they start; the replica rows carry sample values. Compiled and run
    # with the full services below (features and clean).
    $fst = Join-Path $fs 'tests\Shop.Api.Tests'
    Set-Content -Path (Join-Path $fst 'Features\BasketEndpointsTests.Rules.cs') -Encoding UTF8 -Value @'
using Shop.Api.Features.Baskets;

namespace Shop.Api.Tests.Features;

public sealed partial class BasketEndpointsTests
{
    // A rule like "no two baskets with the same label": every request gets its own.
    static partial void AdjustSample(ref BasketRequest request, int sequence, bool changed) =>
        request = request with { Label = $"basket {sequence}" };
}
'@
    Set-Content -Path (Join-Path $fst 'ApiFactory.Seed.cs') -Encoding UTF8 -Value @'
using Shop.Api.Data;

namespace Shop.Api.Tests;

public sealed partial class ApiFactory
{
    // A replica row as the rules need it.
    partial void SeedTestData(ShopDbContext db) => db.ManualReplicas.Find(TestReplicas.Manual)!.Title = "Manual de pruebas";
}
'@
    Set-Content -Path (Join-Path $clean 'tests\Catalog.Api.Tests\Features\VoucherEndpointsTests.Rules.cs') -Encoding UTF8 -Value @'
using Catalog.Api.Features.Vouchers;

namespace Catalog.Api.Tests.Features;

public sealed partial class VoucherEndpointsTests
{
    static partial void AdjustSample(ref VoucherRequest request, int sequence, bool changed) =>
        request = request with { Name = changed ? $"changed {sequence}" : $"voucher {sequence}" };
}
'@
    $basketTests = Get-Content (Join-Path $fst 'Features\BasketEndpointsTests.g.cs') -Raw
    $shopFactory = Get-Content (Join-Path $fst 'ApiFactory.g.cs') -Raw
    $adjustOk = $basketTests.Contains('static partial void AdjustSample(ref BasketRequest request, int sequence, bool changed);') `
        -and $basketTests.Contains('AdjustSample(ref request, Interlocked.Increment(ref samples), changed: true);') `
        -and $basketTests.Contains('private static Task<BasketRequest> DefaultSampleRequestAsync(HttpClient client)') `
        -and $shopFactory.Contains('partial void SeedTestData(ShopDbContext db);') `
        -and $shopFactory.Contains('ManualReplica { Id = TestReplicas.Manual, Title = "') `
        -and (Get-Content (Join-Path $clean 'tests\Catalog.Api.Tests\Features\VoucherEndpointsTests.g.cs') -Raw).Contains('static partial void AdjustSample(ref VoucherRequest request')
    if ($adjustOk) { Pass 'adjustable test data: AdjustSample on every request, SeedTestData, replica rows with sample values' } else { Fail 'adjustable test data' }
    # An operation's event: a past-tense name keeps it (Expired -> ProductExpired, not ProductExpireded), and unsubscribing it
    # removes the subscription even when the consumer has a replica of that entity (a replica only reads Created/Updated/Deleted).
    $uns = Join-Path $Work 'unsubscribe'
    New-Item -ItemType Directory -Path $uns -Force | Out-Null
    Copy-Item $clean (Join-Path $uns 'clean') -Recurse
    Copy-Item $fs (Join-Path $uns 'features') -Recurse
    Invoke-Dotnet $StratumDll entity operation add Product Expired --publish --path (Join-Path $uns 'clean')
    Invoke-Dotnet $StratumDll subscribe (Join-Path $uns 'clean') Product.Expired --path (Join-Path $uns 'features')
    $unsIn = Get-Content (Join-Path $uns 'features\stratum.json') -Raw
    Invoke-Dotnet $StratumDll unsubscribe Catalog Product.Expired --path (Join-Path $uns 'features')
    $unsOut = Get-Content (Join-Path $uns 'features\stratum.json') -Raw
    $unsClean = Get-Content (Join-Path $uns 'clean\stratum.json') -Raw
    if ($unsClean.Contains('"event": "ProductExpired"') -and -not $unsClean.Contains('Expireded') `
        -and $unsIn.Contains('"event": "Expired"') -and -not $unsOut.Contains('"event": "Expired"') -and $unsOut.Contains('"event": "Created"')) {
        Pass 'operation events: a past-tense name keeps it; unsubscribe removes it even with a replica of the entity'
    } else { Fail 'operation event names / unsubscribe' }

    Step 'Guided migrations (stratum migration review)'
    $mig = Join-Path $Work 'migration'
    Copy-Item -Recurse $clean $mig
    $migDir = Join-Path $mig 'src\Catalog.Infrastructure\Migrations'
    New-Item -ItemType Directory -Path $migDir | Out-Null
    $mf = Join-Path $migDir '20990101000000_RenameTitle.cs'
    # What "dotnet ef migrations add" scaffolds for a renamed property: drop + add (the data would be lost).
    $migration = @'
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catalog.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RenameTitle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "tags");

            migrationBuilder.DropColumn(
                name: "Name",
                table: "products");

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "products",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Title",
                table: "products");

            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "products",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");
        }
    }
}
'@
    Set-Content -Path $mf -Value $migration -Encoding UTF8
    $out = Get-DotnetOutput $StratumDll migration review --path $mig --dry-run
    if ($LASTEXITCODE -eq 0 -and $out -like '*RenameColumn*' -and $out -like '*Borra la tabla tags*' -and (Get-Content $mf -Raw) -notlike '*RenameColumn*') {
        Pass 'review --dry-run reports the rename fix and the dropped table without writing'
    } else { $out | Out-String -Width 400 | Write-Host; Fail 'migration review --dry-run' }
    Invoke-Dotnet $StratumDll migration review --path $mig
    $fixed = Get-Content $mf -Raw
    $upPart = $fixed.Substring(0, $fixed.IndexOf('void Down'))
    if ($fixed -like '*migrationBuilder.RenameColumn*' -and $upPart -notlike '*AddColumn*' -and (Get-Content (Join-Path $mig 'stratum.json') -Raw) -notlike '*pendingRenames*') {
        Pass 'review turns drop + add into RenameColumn and clears pendingRenames'
    } else { $fixed | Out-String -Width 400 | Write-Host; Fail 'migration review' }

    # Undo without a database (stratum migration undo --offline): the files out, the snapshot back to the previous model.
    $md = Split-Path $mf -Parent
    Set-Content -Path (Join-Path $md '20980101000000_Initial.cs') -Value '// initial' -Encoding UTF8
    Set-Content -Path (Join-Path $md '20980101000000_Initial.Designer.cs') -Encoding UTF8 -Value @'
partial class Initial
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity("Old", b => { b.Property<string>("Text").HasDefaultValueSql("'}'"); });
    }
}
'@
    Set-Content -Path (Join-Path $md '20990101000000_RenameTitle.Designer.cs') -Encoding UTF8 -Value @'
partial class RenameTitle
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity("New");
    }
}
'@
    $snapshotFile = Join-Path $md 'CatalogDbContextModelSnapshot.cs'
    Set-Content -Path $snapshotFile -Encoding UTF8 -Value @'
partial class CatalogDbContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity("New");
    }
}
'@
    $undo = Get-DotnetOutput $StratumDll migration undo --offline --path $mig
    $undoOk = ($LASTEXITCODE -eq 0) -and -not (Test-Path $mf) -and (Test-Path (Join-Path $md '20980101000000_Initial.cs'))
    $snapshotText = if (Test-Path $snapshotFile) { Get-Content $snapshotFile -Raw } else { '' }
    $undoOk = $undoOk -and $snapshotText.Contains('Entity("Old"') -and -not $snapshotText.Contains('Entity("New"') -and $snapshotText.Contains('void BuildModel')
    $null = Get-DotnetOutput $StratumDll migration undo --offline --path $mig
    if ($undoOk -and ($LASTEXITCODE -eq 0) -and -not (Test-Path $snapshotFile) -and -not (Test-Path (Join-Path $md '20980101000000_Initial.cs'))) {
        Pass 'migration undo --offline: files out, the snapshot back to the previous model (deleted with the first one)'
    } else { $undo | Out-String -Width 400 | Write-Host; Fail 'migration undo' }

    Step 'N-M relations'
    Invoke-Dotnet $StratumDll relation add Supplier Product --many --on-delete cascade --path $full
    Invoke-Dotnet $StratumDll relation add Product Category --many --path $clean
    $supplierEndpoints = Get-Content (Join-Path $rf 'Suppliers\SupplierEndpoints.g.cs') -Raw
    $manyOk = (Get-Content (Join-Path $full 'stratum.json') -Raw) -like '*"name": "ProductIds"*' `
        -and $supplierEndpoints -like '*e.ProductIds.Contains(productId.Value)*' `
        -and $supplierEndpoints -like '*var foundProductIds = await db.Products.Where(e => request.ProductIds.Contains(e.Id))*' `
        -and (Get-Content (Join-Path $rf 'Products\ProductEndpoints.g.cs') -Raw) -like '*row.ProductIds.Remove(id);*' `
        -and (Get-Content (Join-Path $full 'tests\Orders.Api.Tests\Features\SupplierEndpointsTests.g.cs') -Raw) -like '*UnknownIdInAManyToManyListIsRejected*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Categories\CategoryIntegrity.g.cs') -Raw) -like '*e.CategoryIds.Contains(id)*' `
        -and (Get-Content (Join-Path $clean 'src\Catalog.Infrastructure\Persistence\Products\ProductLister.g.cs') -Raw) -like '*e.CategoryIds.Contains(query.CategoryId.Value)*'
    $null = Get-DotnetOutput $StratumDll relation add Product Category --many --optional --path $clean   # expected to fail: N-M is never optional
    if ($manyOk -and $LASTEXITCODE -ne 0) { Pass 'N-M relations: list of ids checked to exist, ?productId= filter, restrict (409) or leave the list on delete' } else { Fail 'N-M relations' }

    Step 'Team templates (.stratum)'
    $team = Join-Path $Work 'team'
    New-Item -ItemType Directory -Path (Join-Path $team 'services') | Out-Null
    Invoke-Dotnet $StratumDll templates eject service/src/__Service__.Api/Program.cs --path $team
    $teamProgram = Join-Path $team '.stratum\templates\service\src\__Service__.Api\Program.cs'
    Set-Content -Path $teamProgram -Value (@('// {{Company}} conventions') + (Get-Content $teamProgram)) -Encoding utf8
    Set-Content -Path (Join-Path $team '.stratum\config.json') -Value '{ "tokens": { "Company": "Acme" } }' -Encoding utf8
    Set-Content -Path (Join-Path $team '.stratum\templates\service\CODEOWNERS') -Value '* @{{Company}}/backend' -Encoding utf8
    New-Item -ItemType File -Path (Join-Path $team '.stratum\templates\service\Dockerfile') -Force | Out-Null
    $teamOrders = Join-Path $team 'services\orders'
    Invoke-Dotnet $StratumDll new Orders -o $teamOrders --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Product --path $teamOrders --props 'Name:string'
    $firstLine = Get-Content (Join-Path $teamOrders 'src\Orders.Api\Program.cs') -TotalCount 1
    $owners = (Get-Content (Join-Path $teamOrders 'CODEOWNERS') -Raw).Trim()
    if ($firstLine -like '*Acme conventions*' -and $owners -eq '* @Acme/backend' -and -not (Test-Path (Join-Path $teamOrders 'Dockerfile'))) {
        Pass 'team templates: replace, add, remove and tokens (found walking up)'
    } else { Fail "team templates (first line: $firstLine, CODEOWNERS: $owners)" }

    Step 'stratum aspire'
    $sys = Join-Path $Work 'system'
    New-Item -ItemType Directory -Path $sys | Out-Null
    Invoke-Dotnet $StratumDll new Orders  -o (Join-Path $sys 'orders')  --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Order --path (Join-Path $sys 'orders') --props 'Number:string, Total:decimal'
    Invoke-Dotnet $StratumDll new Billing -o (Join-Path $sys 'billing') --architecture clean-ddd --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Invoice --path (Join-Path $sys 'billing') --db sqlserver --props 'Number:string'
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path (Join-Path $sys 'orders')
    Invoke-Dotnet $StratumDll events on Order --path (Join-Path $sys 'orders')
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    foreach ($f in 'Shop.AppHost\Shop.AppHost.csproj', 'Shop.AppHost\AppHost.cs', 'Shop.AppHost\StratumServices.g.cs', 'Shop.slnx', '.aspire\settings.json') {
        if (-not (Test-Path (Join-Path $sys $f))) { Fail "missing $f" }
    }
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    if ($hostCode -like '*AddKafka("kafka")*' -and $hostCode -like '*WithKafkaUI*' -and (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw) -like '*Aspire.Hosting.Kafka*') {
        Pass 'AppHost: Kafka + Kafka UI for the services with messaging'
    } else { Fail 'AppHost Kafka' }
    if ($hostCode -like '*AddProject<Projects.Orders_Api>("orders")*' -and $hostCode -like '*connectionName: "Database"*' -and $hostCode -like '*AddPostgres*' -and $hostCode -like '*AddSqlServer*') {
        Pass 'AppHost with both services, their databases and health checks'
    } else { Fail 'AppHost content' }
    $again = (& dotnet $StratumDll aspire --path $sys --name Shop | Out-String)
    if ($again -notmatch '(?m)^  [+~]') { Pass 'stratum aspire is idempotent' } else { Fail 'stratum aspire rewrote files' }
    Invoke-Dotnet $StratumDll cache on --path (Join-Path $sys 'orders')
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    if ($hostCode -like '*var systemCache = builder.AddRedis("cache");*' -and ([regex]::Matches($hostCode, 'WithReference\(systemCache\)')).Count -eq 1 `
        -and (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw) -like '*Include="Aspire.Hosting.Redis"*') {
        Pass 'AppHost: a Redis for the services with cache (only they get ConnectionStrings:cache)'
        if ($hostCode -notlike '*WithContainerRuntimeArgs("--label", "stratum.apphost=Shop.AppHost")*') { Fail 'AppHost: the database server carries the stratum.apphost label' }
    } else { Fail 'AppHost cache' }
    Invoke-Dotnet $StratumDll cache store valkey --path $sys
    $hostProject = Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw
    $again = (& dotnet $StratumDll aspire --path $sys --name Shop | Out-String)
    if ((Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw) -like '*builder.AddValkey("cache")*' -and $hostProject -like '*<StratumCache>valkey</StratumCache>*' `
        -and $hostProject -like '*Include="Aspire.Hosting.Valkey"*' -and $hostProject -notlike '*Aspire.Hosting.Redis*' -and $again -notmatch '(?m)^  [+~]') {
        Pass 'stratum cache store valkey: another server, its package instead of Redis''s, kept by stratum aspire'
    } else { Fail 'cache store' }
    $elsewhere = Join-Path $Work 'elsewhere\payments'
    Invoke-Dotnet $StratumDll new Payments -o $elsewhere --package-source $Pkgs
    Invoke-Dotnet $StratumDll workspace add $elsewhere --path $sys
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    $out = Get-DotnetOutput $StratumDll workspace list --path $sys
    if ((Get-Content (Join-Path $sys 'stratum.workspace.json') -Raw) -like '*../elsewhere/payments*' -and (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw) -like '*elsewhere\payments\src\Payments.Api\Payments.Api.csproj*' -and (Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw) -like '*AddProject<Projects.Payments_Api>("payments")*' -and $out -like '*stratum.workspace.json*') {
        Pass 'a service in another folder joins the system (stratum.workspace.json -> AppHost)'
    } else { Fail 'workspace add' }
    Invoke-Dotnet $StratumDll new Notifications -o (Join-Path $sys 'notifications') --package-source $Pkgs
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    $notifications = Join-Path $sys 'notifications'
    Invoke-Dotnet $StratumDll messaging on --broker azureServiceBus --path $notifications
    Invoke-Dotnet $StratumDll subscribe (Join-Path $sys 'orders') Order.Created --path $notifications
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    $map = Get-DotnetOutput $StratumDll events map --path $sys
    if ($hostCode -like '*AddAzureServiceBus("servicebus")*' -and $hostCode -like '*AddServiceBusSubscription("notifications-orders-order-created", "notifications")*' -and (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw) -like '*Aspire.Hosting.Azure.ServiceBus*' -and (Get-Content (Join-Path $notifications 'src\Notifications.Api\StratumWiring.g.cs') -Raw) -like '*UseAzureServiceBus*' -and $map -like '*no le llegar*') {
        Pass 'Azure Service Bus: emulator, topics and subscriptions in the AppHost; broker mismatch reported'
    } else { $map | Out-String -Width 400 | Write-Host; Fail 'Azure Service Bus' }
    Invoke-Dotnet $StratumDll add entity Notice --path $notifications --props 'Text:string'
    Invoke-Dotnet $StratumDll replica add (Join-Path $sys 'orders') Order --fields 'Number' --path $notifications
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    if ((Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw) -like '*notifications.WithReference(orders);   // initial load of its replicas*' `
        -and (Get-Content (Join-Path $notifications 'stratum.json') -Raw) -like '*"route": "orders"*') {
        Pass "AppHost: a service with replicas gets the publisher's address (initial load)"
    } else { Fail 'AppHost replica reference' }

    # A change of an entity others copy (0.55): its consumers follow it (contract, replica, rename) and the replica reloads.
    $fw = Join-Path $Work 'follow'
    New-Item -ItemType Directory -Force -Path $fw | Out-Null
    $fwInventory = Join-Path $fw 'inventory'
    $fwStore = Join-Path $fw 'store'
    Invoke-Dotnet $StratumDll new Inventory -o $fwInventory --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Product --path $fwInventory --props 'Name:string, Price:decimal'
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path $fwInventory
    Invoke-Dotnet $StratumDll events on Product --path $fwInventory
    Invoke-Dotnet $StratumDll new Store -o $fwStore --package-source $Pkgs
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path $fwStore
    Invoke-Dotnet $StratumDll add entity Cart --path $fwStore --props 'Total:decimal'
    Invoke-Dotnet $StratumDll replica add $fwInventory Product --fields 'Name, Price' --path $fwStore
    $rl = Join-Path $fwStore 'src\Store.Api\Replicas\Inventory'
    $printBefore = [regex]::Match((Get-Content (Join-Path $rl 'ProductReplicaLoader.g.cs') -Raw), 'Fingerprint => "[0-9a-f]*"').Value
    $follow = Get-DotnetOutput $StratumDll entity update Product --props 'Title:string, Price:decimal' --rename Name=Title --path $fwInventory
    $storeModel = Get-Content (Join-Path $fwStore 'stratum.json') -Raw
    $printAfter = [regex]::Match((Get-Content (Join-Path $rl 'ProductReplicaLoader.g.cs') -Raw), 'Fingerprint => "[0-9a-f]*"').Value
    if ($follow.Contains('Store') -and $follow.Contains('pasa a llamarse Title') -and $storeModel.Contains('"entity": "ProductReplica"') -and $storeModel.Contains('"to": "Title"') `
        -and (Get-Content (Join-Path $rl 'ProductReplicaHandler.g.cs') -Raw).Contains('replica.Title = integrationEvent.Title;') `
        -and (Get-Content (Join-Path $rl 'ProductReplica.g.cs') -Raw).Contains('public string Title') `
        -and $printAfter -ne $printBefore -and (Get-Content (Join-Path $fwStore 'src\Store.Api\Replicas\ReplicaLoading.g.cs') -Raw).Contains('__StratumReplicas')) {
        Pass 'a renamed field reaches the services that copy it (contract, replica, pending rename; the replica reloads)'
    } else { $follow | Out-String -Width 400 | Write-Host; Fail 'consumers follow the publisher' }

    # GitHub (0.56): the publish plan (one repository for the system, or one per service), without gh and without writing.
    $ghPlan = (Get-DotnetOutput $StratumDll github publish --owner acme --path $fw) -join "`n"
    $ghPlanSvc = (Get-DotnetOutput $StratumDll github publish --owner acme --layout service --path $fw) -join "`n"
    if ($ghPlan.Contains('acme/follow') -and $ghPlan.Contains('(inventory, store)') -and $ghPlan.Contains('.github/workflows/inventory.yml') `
        -and $ghPlanSvc.Contains('acme/follow-store') -and -not (Test-Path (Join-Path $fw '.git'))) {
        Pass 'github publish: the plan (one repository for the system, or one per service) without writing anything'
    } else { $ghPlan | Out-String -Width 400 | Write-Host; Fail 'github publish plan' }
    # GitHub (0.65): a folder that already points to a GitHub repository is only connected (nothing created, committed or pushed).
    $ghx = Join-Path $Work 'gh-existing'
    if (Test-Path $ghx) { Remove-Item $ghx -Recurse -Force }
    Copy-Item $fw $ghx -Recurse
    Remove-Item (Join-Path $ghx 'stratum.workspace.json') -ErrorAction SilentlyContinue
    $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    & git -C $ghx init -q -b main 2>&1 | Out-Null
    & git -C $ghx add -A 2>&1 | Out-Null
    & git -C $ghx -c user.name=Smoke -c user.email=smoke@example.com commit -qm 'Mi sistema' 2>&1 | Out-Null
    & git -C $ghx remote add origin https://github.com/acme/existing.git 2>&1 | Out-Null
    $ErrorActionPreference = $eap
    $ghxStatus = (Get-DotnetOutput $StratumDll github detect --path $ghx) -join "`n"
    $ghxConnect = (Get-DotnetOutput $StratumDll github connect --path $ghx) -join "`n"
    $ghxCount = (& git -C $ghx rev-list --count HEAD) -join ''
    $ghxFile = Get-Content (Join-Path $ghx 'stratum.workspace.json') -Raw
    if ($ghxStatus.Contains('stratum github connect') -and $ghxConnect.Contains('acme/existing') -and $ghxFile.Contains('"repository": "acme/existing"') `
        -and $ghxFile.Contains('"workflows": false') -and $ghxCount -eq '1' -and -not (Test-Path (Join-Path $ghx '.github'))) {
        Pass 'github: a folder that is already a repository on GitHub is used as it is (nothing created, committed or pushed)'
    } else { $ghxStatus | Out-String -Width 400 | Write-Host; $ghxConnect | Out-String -Width 400 | Write-Host; Fail 'github connect' }
    Remove-Item $ghx -Recurse -Force -ErrorAction SilentlyContinue
    # Worker (stratum new --worker): no public API; it reacts to events, keeps replicas and runs scheduled jobs.
    $mailer = Join-Path $sys 'mailer'
    $wk = Join-Path $mailer 'src\Mailer.Api'
    Invoke-Dotnet $StratumDll new Mailer -o $mailer --worker --package-source $Pkgs
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path $mailer
    Invoke-Dotnet $StratumDll subscribe (Join-Path $sys 'orders') Order.Created --path $mailer
    Invoke-Dotnet $StratumDll job add SendDigest --every 1h30m --path $mailer
    $wkJson = Get-Content (Join-Path $mailer 'stratum.json') -Raw
    $wkWiring = Get-Content (Join-Path $wk 'StratumWiring.g.cs') -Raw
    $wkChecks = [ordered]@{
        'stratum.json: kind worker'      = $wkJson.Contains('"kind": "worker"')
        'stratum.json: postgres'         = $wkJson.Contains('"provider": "postgres"')
        'no ping endpoint'               = -not (Test-Path (Join-Path $wk 'Endpoints\PingEndpoints.cs'))
        'no .http'                       = -not (Test-Path (Join-Path $wk 'Mailer.Api.http'))
        'event handler'                  = Test-Path (Join-Path $wk 'Events\Orders\OrderCreatedHandler.cs')
        'Program.cs: no API group'       = -not (Get-Content (Join-Path $wk 'Program.cs') -Raw).Contains('MapGroup')
        'wiring: no Scalar'              = -not $wkWiring.Contains('MapScalarApiReference')
        'wiring: inbox in its database'  = $wkWiring.Contains('UseEntityFramework<MailerDbContext>')
        'wiring: scheduled jobs'         = $wkWiring.Contains('builder.Services.AddScheduledJobs();')
        'job registration'               = (Get-Content (Join-Path $wk 'Jobs\ScheduledJobs.g.cs') -Raw).Contains('services.AddScheduledJob<SendDigestJob>("SendDigest", TimeSpan.FromSeconds(5400));')
        'job file'                       = (Get-Content (Join-Path $wk 'Jobs\SendDigestJob.cs') -Raw).Contains('public sealed class SendDigestJob')
    }
    $wkFailed = @($wkChecks.Keys | Where-Object { -not $wkChecks[$_] })
    if ($wkFailed.Count -eq 0) { Pass 'worker: no API (no ping, no OpenAPI), its database for the inbox, a handler and a scheduled job' }
    else { Fail "worker ($($wkFailed -join '; '))" }
    $null = Get-DotnetOutput $StratumDll add entity Mail --props 'To:string' --path $mailer
    $entityRefused = $LASTEXITCODE -ne 0
    $null = Get-DotnetOutput $StratumDll feature on openApi --path $mailer
    $openApiRefused = $LASTEXITCODE -ne 0
    $null = Get-DotnetOutput $StratumDll new Bad -o (Join-Path $Work 'bad-worker') --worker --architecture clean-ddd
    $cleanRefused = $LASTEXITCODE -ne 0
    if ($entityRefused -and $openApiRefused -and $cleanRefused) { Pass 'worker: entities, OpenAPI and clean-ddd refused' } else { Fail 'worker rules' }
    $jobFile = Join-Path $wk 'Jobs\SendDigestJob.cs'
    Set-Content -Path $jobFile -Value ((Get-Content $jobFile -Raw).Replace('// TODO: what SendDigest does.', '// mine')) -NoNewline
    Invoke-Dotnet $StratumDll job remove SendDigest --path $mailer
    $removedOk = (Test-Path $jobFile) -and -not (Test-Path (Join-Path $wk 'Jobs\ScheduledJobs.g.cs')) -and -not (Get-Content (Join-Path $wk 'StratumWiring.g.cs') -Raw).Contains('AddScheduledJobs')
    Invoke-Dotnet $StratumDll job add SendDigest --every 1h --path $mailer
    $jobList = Get-DotnetOutput $StratumDll job list --path $mailer
    if ($removedOk -and (Get-Content (Join-Path $wk 'Jobs\ScheduledJobs.g.cs') -Raw).Contains('TimeSpan.FromSeconds(3600)') `
        -and (Get-Content $jobFile -Raw).Contains('// mine') -and $jobList.Contains('SendDigest  cada 1h')) {
        Pass 'job remove/add: the registration goes and comes back; your job file stays'
    } else { Fail 'job remove/add' }
    $null = Get-DotnetOutput $StratumDll job add Bad --every 1s --path $mailer
    $shortRefused = $LASTEXITCODE -ne 0
    $null = Get-DotnetOutput $StratumDll job add Bad --every soon --path $mailer
    $unreadableRefused = $LASTEXITCODE -ne 0
    if ($shortRefused -and $unreadableRefused) { Pass 'job: intervals too short or unreadable are refused' } else { Fail 'job intervals' }
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    if ($hostCode.Contains('AddProject<Projects.Mailer_Api>("mailer")') -and $hostCode.Contains('mailer-db')) { Pass 'AppHost: the worker with its database and Kafka' } else { Fail 'AppHost worker' }
    # Gateway (stratum gateway): one door for the frontend (YARP), proxy or BFF.
    $gw = Join-Path $sys 'Shop.Gateway'
    Invoke-Dotnet $StratumDll gateway on bff --path $sys
    $hostProj = Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    $gwRoutes = Get-Content (Join-Path $gw 'GatewayRoutes.g.cs') -Raw
    $gwStatus = Get-DotnetOutput $StratumDll gateway --path $sys
    # Plain substring checks (.Contains): -like reads [ ] as a wildcard set.
    $gwChecks = [ordered]@{
        'AppHost csproj: StratumGateway bff' = $hostProj.Contains('<StratumGateway>bff</StratumGateway>')
        'AppHost csproj: gateway reference'  = $hostProj.Contains('Shop.Gateway.csproj')
        'AppHost: AddProject gateway'        = $hostCode.Contains('builder.AddProject<Projects.Shop_Gateway>("gateway")')
        'AppHost: external endpoints'        = $hostCode.Contains('.WithExternalHttpEndpoints()')
        'routes: orders entity'              = $gwRoutes.Contains('("orders", "orders"),')
        'routes: billing service'            = $gwRoutes.Contains('["billing"] = "https+http://billing",')
        'csproj: OpenIdConnect package'      = (Get-Content (Join-Path $gw 'Shop.Gateway.csproj') -Raw).Contains('Microsoft.AspNetCore.Authentication.OpenIdConnect')
        'wiring: AddOpenIdConnect'           = (Get-Content (Join-Path $gw 'GatewayWiring.g.cs') -Raw).Contains('AddOpenIdConnect')
        'wiring: cookie names per system'    = (Get-Content (Join-Path $gw 'GatewayWiring.g.cs') -Raw).Contains('public const string CookiePrefix = "shop";')
        'wiring: correlation cookie name'    = (Get-Content (Join-Path $gw 'GatewayWiring.g.cs') -Raw).Contains('options.CorrelationCookie.Name = CookiePrefix + ".correlation.";')
        'wiring: session kept here'          = (Get-Content (Join-Path $gw 'GatewayWiring.g.cs') -Raw).Contains('public sealed class GatewaySessionStore(IDistributedCache cache, IDataProtectionProvider protection) : ITicketStore')
        'Program.cs: using'                  = (Get-Content (Join-Path $gw 'Program.cs') -Raw).Contains('using Shop.Gateway;')
        'slnx: gateway project'              = (Get-Content (Join-Path $sys 'Shop.slnx') -Raw).Contains('Shop.Gateway/Shop.Gateway.csproj')
        'stratum gateway: routes'            = "$gwStatus".Contains('/api/v1/orders')
    }
    $gwFailed = @($gwChecks.Keys | Where-Object { -not $gwChecks[$_] })
    if ($gwFailed.Count -eq 0) {
        Pass 'gateway (BFF): YARP project, routes per entity and per service, OpenID Connect session (kept here, cookies named per system), in the AppHost'
    } else { Fail "gateway bff ($($gwFailed -join '; '))" }
    Add-Content (Join-Path $gw 'Program.cs') '// mine'
    Invoke-Dotnet $StratumDll gateway on proxy --path $sys
    $proxyOk = (Get-Content (Join-Path $gw 'Shop.Gateway.csproj') -Raw) -notlike '*OpenIdConnect*' `
        -and (Get-Content (Join-Path $gw 'GatewayWiring.g.cs') -Raw) -notlike '*OpenIdConnect*' `
        -and (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw) -like '*<StratumGateway>proxy</StratumGateway>*' `
        -and (Get-Content (Join-Path $gw 'Program.cs') -Raw) -like '*// mine*'
    Invoke-Dotnet $StratumDll gateway off --path $sys
    if ($proxyOk -and (Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw) -notlike '*Shop_Gateway*' `
        -and (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw) -notlike '*Gateway*' -and (Test-Path (Join-Path $gw 'Program.cs'))) {
        Pass 'gateway: proxy mode drops OpenID Connect, off takes it out of the AppHost; your Program.cs stays'
    } else { Fail 'gateway proxy/off' }
    Invoke-Dotnet $StratumDll gateway on bff --path $sys   # stays on: the Studio and the AppHost build (online) use it
    if (-not (Get-Content (Join-Path $gw 'GatewayRoutes.g.cs') -Raw).Contains('mailer') -and -not (Get-Content (Join-Path $gw 'GatewayWiring.g.cs') -Raw).Contains('mailer')) {
        Pass 'gateway: workers stay out (no public API)'
    } else { Fail 'gateway worker' }
    # Local identity provider (stratum identity keycloak): Keycloak in aspire run, wired to the BFF gateway.
    Invoke-Dotnet $StratumDll identity keycloak --path $sys
    $realm = Join-Path $sys 'Shop.AppHost\Realms\shop.json'
    $hostProj = Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    $realmText = Get-Content $realm -Raw
    $idChecks = [ordered]@{
        'csproj: StratumIdentity'    = $hostProj.Contains('<StratumIdentity>keycloak</StratumIdentity>')
        'csproj: Keycloak package'   = $hostProj.Contains('Aspire.Hosting.Keycloak')
        'AppHost: AddKeycloak'       = $hostCode.Contains('builder.AddKeycloak("keycloak", 8180).WithRealmImport("Realms");')
        'AppHost: gateway client'    = $hostCode.Contains('"Gateway__Oidc__ClientId", "shop-gateway"')
        'realm: gateway client'      = $realmText.Contains('"clientId": "shop-gateway"')
        'realm: audience'            = $realmText.Contains('"audience-orders"')
        'realm: demo user'           = $realmText.Contains('"username": "demo"')
        'realm: offline_access'      = $realmText.Contains('"offline_access"')
    }
    $idFailed = @($idChecks.Keys | Where-Object { -not $idChecks[$_] })
    if ($idFailed.Count -eq 0) { Pass 'identity: Keycloak realm (gateway client, audiences, demo user) wired to the BFF in aspire run' } else { Fail "identity keycloak ($($idFailed -join '; '))" }
    $secret = ([regex]'"secret": "[^"]*"').Match($realmText).Value
    Set-Content -Path $realm -Value $realmText.Replace('"username": "demo"', '"username": "mine"') -NoNewline
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    $realmText = Get-Content $realm -Raw
    $idStatus = Get-DotnetOutput $StratumDll identity --path $sys
    if ($realmText.Contains('"username": "mine"') -and ([regex]'"secret": "[^"]*"').Match($realmText).Value -eq $secret -and "$idStatus".Contains('demo / demo')) {
        Pass 'identity: the realm is yours (users kept, same secret)'
    } else { Fail 'identity realm kept' }
    if ($realmText.Contains('"clientId": "shop-scenarios"') -and $realmText.Contains('"directAccessGrantsEnabled": true')) {
        Pass 'identity: the realm has the scenarios'' client (password grant, for "as" in scenario requests)'
    } else { Fail 'identity scenarios client' }
    # Backoffice (stratum backoffice): React + TypeScript + Vite from the services, served by the gateway at /backoffice/.
    # Stays on: the online AppHost build below compiles it (AddViteApp) and the gateway's routes for it.
    $boOut = Get-DotnetOutput $StratumDll backoffice on --path $sys
    $bo = Join-Path $sys 'Shop.Backoffice'
    $boEntity = Get-DotnetOutput $StratumDll backoffice entity Order --display Number --columns 'Number, Total, CreatedAt' --label 'Number=Num' --path $sys
    $boBad = Get-DotnetOutput $StratumDll backoffice entity Order --hide Number --path $sys
    $boModel = Get-Content (Join-Path $bo 'src\stratum\model.g.ts') -Raw
    $boHost = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    $boWiring = Get-Content (Join-Path $sys 'Shop.Gateway\GatewayWiring.g.cs') -Raw
    if ($boOut -like '*backoffice Shop.Backoffice*BFF*' -and $boEntity -like '*columnas: Number, Total, CreatedAt*' -and $boBad -like '*no puede ocultarla*' `
        -and $boHost -like '*builder.AddViteApp("backoffice", "../Shop.Backoffice")*' -and $boHost -like '*Gateway__Backoffice__Url*' -and $boHost -like '*VITE_GATEWAY_URL*' `
        -and $boWiring -like '*app.Use(BackofficeBase)*' -and $boWiring -notlike '*MapGet(BackofficePrefix*' `
        -and $boModel -like '*"key": "orders.Order"*' -and $boModel -like '*"label": "Num"*' `
        -and (Test-Path (Join-Path $bo 'package.json')) -and (Test-Path (Join-Path $bo 'src\custom\index.tsx')) -and (Test-Path (Join-Path $bo 'src\stratum\api\orders.g.ts'))) {
        Pass 'backoffice: React + Vite app from the model (typed client, AppHost with Vite, gateway at /backoffice/), entity settings'
    } else { Write-Host $boOut; Write-Host $boEntity; Write-Host $boBad; Fail 'backoffice' }
    if (Get-Command npm -ErrorAction SilentlyContinue) {
        Push-Location $bo
        $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'   # npm writes its warnings to stderr
        try {
            & npm install --no-audit --no-fund 2>&1 | ForEach-Object { "$_" } | Set-Content (Join-Path $work 'npm.log')
            $npmInstall = $LASTEXITCODE
            $npmBuild = 1
            if ($npmInstall -eq 0) {
                & npm run build 2>&1 | ForEach-Object { "$_" } | Set-Content (Join-Path $work 'backoffice-build.log')
                $npmBuild = $LASTEXITCODE
            }
        } finally { $ErrorActionPreference = $eap; Pop-Location }
        if ($npmInstall -ne 0) {
            Write-Host '  - backoffice build skipped (npm install failed: see npm.log)'
        } elseif ($npmBuild -eq 0 -and (Test-Path (Join-Path $sys 'Shop.Gateway\wwwroot\backoffice\index.html'))) {
            Pass 'backoffice: npm run build (TypeScript checks the generated model and client) into the gateway wwwroot/backoffice'
            # What the forms send: numbers as JSON numbers at every level (a number input gives text; the API can't read "12.5").
            Copy-Item (Join-Path $PSScriptRoot 'backoffice-request-check.ts') (Join-Path $bo 'request-check.ts')
            Push-Location $bo
            $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
            try {
                $rcOut = & npx --no-install vite build --ssr request-check.ts --outDir .request-check --emptyOutDir --logLevel error 2>&1 | ForEach-Object { "$_" }
                $rcCode = $LASTEXITCODE
                if ($rcCode -eq 0) {
                    $rcOut = & node .request-check/request-check.js 2>&1 | ForEach-Object { "$_" }
                    $rcCode = $LASTEXITCODE
                }
            } finally { $ErrorActionPreference = $eap; Pop-Location }
            Remove-Item (Join-Path $bo 'request-check.ts'), (Join-Path $bo '.request-check') -Recurse -Force -ErrorAction SilentlyContinue
            if ($rcCode -eq 0) { Pass "backoffice: the forms send numbers as numbers, inside value objects, items and lists too ($rcOut)" }
            else { $rcOut | Write-Host; Fail 'backoffice request bodies' }
        } else { Get-Content (Join-Path $work 'backoffice-build.log') -Tail 30 | Write-Host; Fail 'backoffice build' }
    } else {
        Write-Host '  - backoffice build skipped (Node.js / npm not installed)'
    }
    # Scenarios: written against the model (stratum scenario new / check). Running them needs the system running.
    $scFolder = Join-Path $sys 'scenarios'
    New-Item -ItemType Directory -Force -Path $scFolder | Out-Null
    [IO.File]::WriteAllText((Join-Path $scFolder 'pedido-creado.scenario.json'), '{ "name": "Pedido creado", "steps": [ { "request": "POST orders /api/v1/orders", "body": { "number": "A-{{$run}}" }, "expect": 201, "capture": { "orderId": "$.id" } }, { "event": "orders.order-created", "handledBy": ["notifications"], "within": "5s" } ] }')
    $scCheck = Get-DotnetOutput $StratumDll scenario check --path $sys
    $scCheckCode = $LASTEXITCODE
    [IO.File]::WriteAllText((Join-Path $scFolder 'mal.scenario.json'), '{ "name": "Mal", "steps": [ { "request": "POST nadie /x" }, { "event": "orders.order-created", "handledBy": ["billing"] }, { "wait": "x" } ] }')
    $scBad = Get-DotnetOutput $StratumDll scenario check mal --path $sys
    $scBadCode = $LASTEXITCODE
    $scNew = Get-DotnetOutput $StratumDll scenario new "Pedido nuevo" --path $sys
    $scList = Get-DotnetOutput $StratumDll scenario list --path $sys
    $scNewFile = Join-Path $scFolder 'pedido-nuevo.scenario.json'
    if ($scCheckCode -eq 0 -and $scBadCode -eq 1 -and $scBad -like "*paso 1: No hay ning*servicio 'nadie'*" -and $scBad -like '*paso 2: billing no escucha orders.order-created*' `
        -and $scBad -like '*paso 3: "wait" es una pausa*' -and (Test-Path $scNewFile) -and (Get-Content $scNewFile -Raw).Contains('"request": "POST orders /api/v1/orders"') `
        -and $scNew -like '*stratum scenario run pedido-nuevo*' -and $scList -like '*pedido-creado*Pedido creado*' -and $scList -like '*3 escenario(s)*') {
        Pass 'scenario: new (a first request of the system), list and check against the model (step-numbered problems)'
    } else { Write-Host $scCheck; Write-Host $scBad; Write-Host $scList; Fail 'scenario new / list / check' }
    Remove-Item -Recurse -Force $scFolder
    $dbList = Get-DotnetOutput $StratumDll database --path $sys
    $dbDrop = Get-DotnetOutput $StratumDll database drop orders-db --path $sys
    if (-not $dbList.Contains('Exception') -and $dbDrop.Contains('Repite con --yes')) { Pass "stratum database: lists the system's databases; drop asks for --yes" } else { Fail "stratum database: $dbList / $dbDrop" }
    $gwProj = Join-Path $gw 'Shop.Gateway.csproj'
    Set-Content -Path $gwProj -Value ((Get-Content $gwProj -Raw) -replace '(Include="StratumKit\.ServiceDefaults" Version=")[^"]*"', '${1}0.1.0"') -NoNewline
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    $gwProjText = Get-Content $gwProj -Raw
    if ($gwProjText -match 'Include="StratumKit\.ServiceDefaults" Version="[0-9][^" ]*" />' -and -not $gwProjText.Contains('Version="0.1.0"')) {
        Pass 'gateway: an older StratumKit version is brought up to this one (well-formed)'
    } else { Fail 'gateway package version' }
    $ordersWiring = Get-Content (Join-Path $sys 'orders\src\Orders.Api\StratumWiring.g.cs') -Raw
    if ((Get-Content (Join-Path $gw 'GatewayWiring.g.cs') -Raw).Contains('["RequestHeader"] = "X-Forwarded-Prefix"') `
        -and $ordersWiring.Contains('app.UseForwardedHeaders();') -and $ordersWiring.Contains('ForwardedHeaders.XForwardedPrefix')) {
        Pass 'gateway: services learn its address and prefix (Scalar through the gateway calls the gateway)'
    } else { Fail 'gateway forwarded prefix' }
    # A schema per service (0.52): its tables in it, in its own database or in the monolith's shared one.
    $schemaChecks = [ordered]@{
        'orders: schema'           = (Get-Content (Join-Path $sys 'orders\stratum.json') -Raw).Contains('"schema": "orders"')
        'billing: schema'          = (Get-Content (Join-Path $sys 'billing\stratum.json') -Raw).Contains('"schema": "billing"')
        'orders: entity config'    = (Get-Content (Join-Path $sys 'orders\src\Orders.Api\Features\Orders\OrderConfiguration.g.cs') -Raw).Contains('builder.Metadata.Model.SetDefaultSchema("orders");')
        'billing: entity config'   = (Get-Content (Join-Path $sys 'billing\src\Billing.Infrastructure\Persistence\Invoices\InvoiceConfiguration.g.cs') -Raw).Contains('builder.Metadata.Model.SetDefaultSchema("billing");')
        'orders: messaging config' = (Get-Content (Join-Path $sys 'orders\src\Orders.Api\Data\MessagingConfiguration.g.cs') -Raw).Contains('SetDefaultSchema("orders")')
        'orders: migrator'         = (Get-Content (Join-Path $sys 'orders\src\Orders.Api\Data\DatabaseMigrator.cs') -Raw).Contains('CreateTablesAsync')
    }
    $schemaFailed = @($schemaChecks.Keys | Where-Object { -not $schemaChecks[$_] })
    if ($schemaFailed.Count -eq 0) { Pass 'schema per service: its tables (entities, outbox, inbox) in the orders / billing schema' } else { Fail "schema per service ($($schemaFailed -join '; '))" }
    $legacy = Join-Path $Work 'legacy-schema'
    Invoke-Dotnet $StratumDll new Legacy -o $legacy --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Thing --props 'Name:string' --path $legacy
    $legacyJson = Join-Path $legacy 'stratum.json'
    Set-Content -Path $legacyJson -Value ((Get-Content $legacyJson -Raw) -replace ',\s*"schema": "legacy"', '') -NoNewline
    Invoke-Dotnet $StratumDll feature off ci --path $legacy   # regenerates: its tables back in the default schema
    $thingConfig = Join-Path $legacy 'src\Legacy.Api\Features\Things\ThingConfiguration.g.cs'
    $withoutSchema = -not (Get-Content $thingConfig -Raw).Contains('SetDefaultSchema')
    Invoke-Dotnet $StratumDll workspace add $legacy --path $sys
    $schemaOut = Get-DotnetOutput $StratumDll database schema Legacy --path $sys
    $schemaAgain = Get-DotnetOutput $StratumDll database schema Legacy --path $sys
    if ($withoutSchema -and (Get-Content $legacyJson -Raw).Contains('"schema": "legacy"') -and (Get-Content $thingConfig -Raw).Contains('SetDefaultSchema("legacy")') `
        -and $schemaOut.Contains('MoveToSchema') -and $schemaAgain.Contains('ya tiene sus tablas en el esquema legacy')) {
        Pass 'database schema: a service from before 0.52 moves its tables to its schema (with a migration)'
    } else { Fail "database schema: $schemaOut" }
    Invoke-Dotnet $StratumDll workspace remove $legacy --path $sys
    # Modular monolith (stratum monolith): every service runs inside the gateway's process; events in the process.
    Invoke-Dotnet $StratumDll monolith on --path $sys
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    $modules = Get-Content (Join-Path $gw 'GatewayModules.g.cs') -Raw
    $moduleTargets = Get-Content (Join-Path $gw 'StratumModules.g.targets') -Raw
    $again = Get-DotnetOutput $StratumDll aspire --path $sys --name Shop
    $monoChecks = [ordered]@{
        'AppHost: StratumMonolith'         = (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw).Contains('<StratumMonolith>true</StratumMonolith>')
        'modules: orders'                  = $modules.Contains('new("orders", () => typeof(global::Orders.Api.ServiceOptions).Assembly, ')
        'modules: mailer (worker)'         = $modules.Contains('new("mailer", () => typeof(global::Mailer.Api.ServiceOptions).Assembly, ')
        'modules: payments (elsewhere)'    = $modules.Contains('new("payments", ')
        'wiring: AddModules'               = (Get-Content (Join-Path $gw 'GatewayWiring.g.cs') -Raw).Contains('builder.AddModules();')
        'targets: orders project'          = $moduleTargets.Contains('Include="..\orders\src\Orders.Api\Orders.Api.csproj"')
        'targets: orders settings'         = $moduleTargets.Contains('Link="modules\orders\%(Filename)%(Extension)"')
        'gateway csproj: import'           = (Get-Content (Join-Path $gw 'Shop.Gateway.csproj') -Raw).Contains('<Import Project="StratumModules.g.targets"')
        'AppHost: no service projects'     = -not $hostCode.Contains('AddProject<Projects.Orders_Api>')
        'AppHost: no Kafka'                = -not $hostCode.Contains('AddKafka')
        'AppHost: no Service Bus'          = -not $hostCode.Contains('AddAzureServiceBus')
        'AppHost: shared postgres database' = $hostCode.Contains('var systemDb = postgres.AddDatabase("shop-db");')
        'AppHost: shared sqlserver database' = $hostCode.Contains('sqlserver.AddDatabase("shop-sqlserver-db")')
        'AppHost: databases to the gateway' = $hostCode.Contains('.WithReference(systemDb)') -and $hostCode.Contains('.WithReference(systemSqlServerDb)')
        'modules: orders in shop-db'        = $modules -match 'new\("orders", \(\) => typeof\(global::Orders\.Api\.ServiceOptions\)\.Assembly, \d+, "shop-db"\)'
        'modules: billing in shop-sqlserver-db' = $modules -match 'new\("billing", \(\) => typeof\(global::Billing\.Api\.ServiceOptions\)\.Assembly, \d+, "shop-sqlserver-db"\)'
        'AppHost: Orders is the gateway'   = $hostCode.Contains('Orders = systemGateway,')
        'services: UseBroker'              = (Get-Content (Join-Path $sys 'orders\src\Orders.Api\StratumWiring.g.cs') -Raw).Contains('UseBroker(builder.Configuration, broker => broker')
        'aspire idempotent'                = -not ($again -match '(?m)^  [+~]')
    }
    $monoFailed = @($monoChecks.Keys | Where-Object { -not $monoChecks[$_] })
    if ($monoFailed.Count -eq 0) { Pass 'monolith: the services as modules of the gateway, one database per server with a schema per module (no Kafka/Service Bus); idempotent' }
    else { Fail "monolith on ($($monoFailed -join '; '))" }
    $null = Get-DotnetOutput $StratumDll gateway off --path $sys
    $gatewayKept = $LASTEXITCODE -ne 0
    if ($gatewayKept -and (Get-DotnetOutput $StratumDll monolith --path $sys).Contains('Monolito modular')) { Pass "monolith: the gateway can't go while it holds the services" } else { Fail 'monolith gateway' }
    # One module out of the monolith (stratum monolith extract): a microservice next to it, the broker back for every module.
    $appHostProject = Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj'
    $extractPlan = Get-DotnetOutput $StratumDll monolith extract Orders --move-data --path $sys
    if (-not ($extractPlan.Contains('Orders: esquema orders, shop-db') -and $extractPlan.Contains('Repite con --yes') -and -not (Get-Content $appHostProject -Raw).Contains('StratumExtracted'))) {
        Fail "monolith extract --move-data plan: $extractPlan"
    }
    Invoke-Dotnet $StratumDll monolith extract Orders --path $sys
    $modulesCode = Get-Content (Join-Path $gw 'GatewayModules.g.cs') -Raw
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    $again = Get-DotnetOutput $StratumDll aspire --path $sys --name Shop
    if ((Get-Content $appHostProject -Raw).Contains('<StratumExtracted>orders</StratumExtracted>') -and -not $modulesCode.Contains('new("orders", ') `
        -and $modulesCode.Contains('new("mailer", ') -and $modulesCode.Contains('InProcessEvents = false;') `
        -and -not (Get-Content (Join-Path $gw 'StratumModules.g.targets') -Raw).Contains('Orders.Api.csproj') `
        -and $hostCode.Contains('AddProject<Projects.Orders_Api>("orders")') -and $hostCode.Contains('postgres.AddDatabase("orders-db")') `
        -and $hostCode.Contains('AddKafka') -and $hostCode.Contains('.WithReference(orders)') `
        -and (Get-DotnetOutput $StratumDll monolith --path $sys).Contains('Fuera, como microservicios: orders') -and -not ($again -match '(?m)^  [+~]')) {
        Pass 'monolith extract: one service out as a microservice (own project and database), the broker back for the modules; idempotent'
    } else { Fail 'monolith extract' }
    Invoke-Dotnet $StratumDll monolith include orders --path $sys
    $modulesCode = Get-Content (Join-Path $gw 'GatewayModules.g.cs') -Raw
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    if (-not (Get-Content $appHostProject -Raw).Contains('StratumExtracted') -and $modulesCode.Contains('new("orders", ') -and $modulesCode.Contains('InProcessEvents = true;') `
        -and -not $hostCode.Contains('AddProject<Projects.Orders_Api>') -and -not $hostCode.Contains('AddKafka')) {
        Pass 'monolith include: the service back in as a module (events in the process again)'
    } else { Fail 'monolith include' }
    $movePlan = Get-DotnetOutput $StratumDll monolith off --move-data --path $sys
    if ($movePlan.Contains('Orders: esquema orders, shop-db') -and $movePlan.Contains('orders-db') -and $movePlan.Contains('Billing: SQL Server') -and $movePlan.Contains('Repite con --yes') `
        -and (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw).Contains('<StratumMonolith>true</StratumMonolith>')) {
        Pass 'monolith off --move-data: shows which schemas move where (nothing changes without --yes)'
    } else { Fail "move-data plan: $movePlan" }
    $offOut = Get-DotnetOutput $StratumDll monolith off --path $sys
    if (-not ($offOut.Contains('no se han movido') -and $offOut.Contains('--move-data'))) { Fail "monolith off: no hint about the data: $offOut" }
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    if ($hostCode.Contains('AddProject<Projects.Orders_Api>("orders")') -and $hostCode.Contains('AddKafka') -and -not (Test-Path (Join-Path $gw 'GatewayModules.g.cs')) `
        -and -not (Test-Path (Join-Path $gw 'StratumModules.g.targets')) -and -not (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw).Contains('StratumMonolith') `
        -and -not (Get-Content (Join-Path $gw 'GatewayWiring.g.cs') -Raw).Contains('AddModules')) {
        Pass 'monolith off: back to microservices (one project per service, Kafka back)'
    } else { Fail 'monolith off' }
    # Deployment (stratum deploy): optional targets in the AppHost, for "aspire deploy".
    $dsys = Join-Path $Work 'system-docker'
    New-Item -ItemType Directory -Path $dsys -Force | Out-Null
    Copy-Item (Join-Path $sys 'orders'), (Join-Path $sys 'billing') -Destination $dsys -Recurse
    Invoke-Dotnet $StratumDll aspire --path $dsys --name Store
    Invoke-Dotnet $StratumDll deploy add docker --path $dsys
    Invoke-Dotnet $StratumDll gateway on --path $dsys      # proxy: the online AppHost build compiles that mode too
    Invoke-Dotnet $StratumDll deploy add azure --path $sys
    $storeProj = Get-Content (Join-Path $dsys 'Store.AppHost\Store.AppHost.csproj') -Raw
    $shopProj = Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw
    $shopHost = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    $deployOk = $storeProj -like '*<StratumDeploy>docker</StratumDeploy>*' -and $storeProj -like '*Aspire.Hosting.Docker*' `
        -and (Get-Content (Join-Path $dsys 'Store.AppHost\StratumServices.g.cs') -Raw) -like '*AddDockerComposeEnvironment("compose")*' `
        -and $shopProj -like '*<StratumDeploy>azure</StratumDeploy>*' -and $shopProj -like '*Aspire.Hosting.Azure.AppContainers*' -and $shopProj -like '*Aspire.Hosting.Azure.Sql*' `
        -and $shopHost -like '*AddAzureContainerAppEnvironment("aca")*' -and $shopHost -like '*AddAzurePostgresFlexibleServer("postgres").WithPasswordAuthentication()*'
    $null = Get-DotnetOutput $StratumDll deploy add docker --path $sys   # expected to fail: Service Bus only deploys to Azure
    if ($deployOk -and $LASTEXITCODE -ne 0) { Pass 'deploy: Docker Compose and Azure Container Apps as optional targets of the AppHost (Service Bus only to Azure)' } else { Fail 'deploy targets' }
    # On a server of yours (stratum deploy add docker --public-url): Caddy with HTTPS in front of the gateway, every other
    # port only on the server, Keycloak at /auth and the backoffice's build in the gateway's image.
    $srvIp = Get-DotnetOutput $StratumDll deploy url https://203.0.113.7 --path $dsys
    $srvPort = Get-DotnetOutput $StratumDll deploy url https://shop.example.com:8443 --path $dsys
    $srvAz = Get-DotnetOutput $StratumDll deploy url https://shop.example.com --path $sys
    $srvOut = Get-DotnetOutput $StratumDll deploy add docker --public-url https://1-2-3-4.sslip.io --path $dsys
    $dhcPath = Join-Path $dsys 'Store.AppHost\StratumServices.g.cs'
    $dhc = Get-Content $dhcPath -Raw
    $caddyfile = Get-Content (Join-Path $dsys 'Store.AppHost\Deploy\Caddyfile') -Raw
    $srvOk = $srvIp.Contains('https://203-0-113-7.sslip.io') -and $srvPort.Contains('lleva puerto') -and $srvAz.Contains('con Docker') `
        -and $srvOut.Contains('servidor: https://1-2-3-4.sslip.io') -and $srvOut.Contains('Store.AppHost/.deploy/secrets.json') `
        -and (Get-Content (Join-Path $dsys 'Store.AppHost\Store.AppHost.csproj') -Raw).Contains('<StratumPublicUrl>https://1-2-3-4.sslip.io</StratumPublicUrl>') `
        -and $caddyfile.Contains('{$STRATUM_PUBLIC_HOST} {') -and $caddyfile.Contains('reverse_proxy {$GATEWAY_URL}') `
        -and $dhc.Contains('server = new StratumServer(builder, "https://1-2-3-4.sslip.io");') `
        -and $dhc.Contains('.WithDashboard(dashboard => dashboard.WithHostPort(18888))') -and $dhc.Contains('.ConfigureComposeFile(server.Lockdown);') `
        -and $dhc.Contains('builder.AddContainer("caddy", "caddy", "2")') -and $dhc.Contains('.WithHttpsEndpoint(port: 443, targetPort: 443, name: "https")') `
        -and $dhc.Contains('"KEYCLOAK_URL", systemGateway.GetEndpoint("http")') -and -not $dhc.Contains('serverKeycloak') `
        -and $dhc.Contains('systemGateway.WithEnvironment("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true");')
    Invoke-Dotnet $StratumDll aspire --path $dsys --name Store
    $srvOk = $srvOk -and (Get-Content (Join-Path $dsys 'Store.AppHost\Store.AppHost.csproj') -Raw).Contains('<StratumPublicUrl>https://1-2-3-4.sslip.io</StratumPublicUrl>')
    Invoke-Dotnet $StratumDll deploy url none --path $dsys
    $srvOk = $srvOk -and -not (Get-Content (Join-Path $dsys 'Store.AppHost\Store.AppHost.csproj') -Raw).Contains('StratumPublicUrl') -and -not (Get-Content $dhcPath -Raw).Contains('StratumServer')
    Invoke-Dotnet $StratumDll deploy url https://1-2-3-4.sslip.io --path $dsys
    if ($srvOk -and (Get-Content $dhcPath -Raw).Contains('StratumServer')) {
        Pass 'deploy on a server: Caddy (HTTPS) in front of the gateway, the other ports closed; the address is kept, changed or taken out'
    } else { Write-Host $srvIp; Write-Host $srvPort; Write-Host $srvAz; Write-Host $srvOut; Fail 'deploy on a server' }
    # With Keycloak and the backoffice (a copy: the system above keeps its proxy gateway for the online AppHost build).
    $ksrv = Join-Path $Work 'system-server'
    if (Test-Path $ksrv) { Remove-Item $ksrv -Recurse -Force }
    Copy-Item $dsys -Destination $ksrv -Recurse
    Invoke-Dotnet $StratumDll gateway on bff --path $ksrv
    Invoke-Dotnet $StratumDll identity keycloak --path $ksrv
    Invoke-Dotnet $StratumDll backoffice on --path $ksrv
    $khcPath = Join-Path $ksrv 'Store.AppHost\StratumServices.g.cs'
    $khc = Get-Content $khcPath -Raw
    if ($khc.Contains('var serverKeycloak = builder.AddKeycloak("keycloak", adminPassword: builder.AddParameter("keycloak-admin-password", server.Secret("keycloak-admin"), secret: true))') `
        -and $khc.Contains('.WithRealmImport(server.Realm("Realms/store.json", "store-gateway", "store-spa", "store-scenarios"))') `
        -and $khc.Contains('.WithEnvironment("KC_HOSTNAME", server.Url + "/auth")') -and $khc.Contains('.WithEnvironment("KC_PROXY_HEADERS", "xforwarded")') `
        -and $khc.Contains('.WithEnvironment("Gateway__Oidc__ClientSecret", server.Secret("gateway-client"));') `
        -and $khc.Contains('"KEYCLOAK_URL", serverKeycloak.GetEndpoint("http")') `
        -and $khc.Contains('StratumDeploy.BuildBackoffice(builder, "../Store.Backoffice");') -and $khc.Contains('public static void BuildBackoffice')) {
        Pass 'deploy on a server: Keycloak at /auth with the server''s realm and passwords; the backoffice built when deploying'
    } else { Fail 'deploy on a server with Keycloak' }
    # Monitoring on the server (stratum deploy monitoring on): Grafana behind Caddy at /grafana, the telemetry to its collector.
    $monNoUrl = Get-DotnetOutput $StratumDll deploy monitoring on --path $sys
    $monOn = Get-DotnetOutput $StratumDll deploy monitoring on --path $dsys
    $monList = Get-DotnetOutput $StratumDll deploy --path $dsys
    $dhc = Get-Content $dhcPath -Raw
    $dashboard = Get-Content (Join-Path $dsys 'Store.AppHost\Deploy\grafana\dashboards\services.g.json') -Raw | ConvertFrom-Json
    $monOk = $monNoUrl.Contains('primero stratum deploy add docker --public-url') -and $monOn.Contains('Grafana en https://1-2-3-4.sslip.io/grafana') `
        -and $monList.Contains('Grafana') `
        -and (Get-Content (Join-Path $dsys 'Store.AppHost\Store.AppHost.csproj') -Raw).Contains('<StratumMonitoring>true</StratumMonitoring>') `
        -and $dhc.Contains('builder.AddContainer("grafana", "grafana/otel-lgtm", "0.43.0")') -and $dhc.Contains('server.Collector = "http://grafana:4317";') `
        -and $dhc.Contains('.WithEnvironment("GF_AUTH_ANONYMOUS_ENABLED", "false")') -and $dhc.Contains('"GRAFANA_URL", grafana.GetEndpoint("http")') `
        -and (Get-Content (Join-Path $dsys 'Store.AppHost\Deploy\Caddyfile') -Raw).Contains('reverse_proxy {$GRAFANA_URL}') `
        -and $dashboard.uid -eq 'stratum-services' -and @($dashboard.panels).Count -eq 6
    Invoke-Dotnet $StratumDll deploy monitoring off --path $dsys
    $dhc = Get-Content $dhcPath -Raw
    $monOk = $monOk -and -not (Get-Content (Join-Path $dsys 'Store.AppHost\Store.AppHost.csproj') -Raw).Contains('StratumMonitoring') `
        -and -not $dhc.Contains('AddContainer("grafana"') -and $dhc.Contains('"GRAFANA_URL", systemGateway.GetEndpoint("http")')
    Invoke-Dotnet $StratumDll deploy monitoring on --path $dsys
    if ($monOk -and (Get-Content $dhcPath -Raw).Contains('AddContainer("grafana"')) {
        Pass 'deploy on a server: Grafana at /grafana (dashboards of the system, its password, no anonymous access), the services'' telemetry to it'
    } else { Write-Host $monNoUrl; Write-Host $monOn; Write-Host $monList; Fail 'deploy on a server: monitoring' }
    # The backups stay on in both: the online builds below compile them with the real Aspire.
    Invoke-Dotnet $StratumDll deploy backups on --copy-to fuera:copias/store --path $dsys
    Invoke-Dotnet $StratumDll deploy backups on --copy-to fuera:copias/store --path $ksrv
    # A Caddyfile of yours without Grafana's route: left as it is, with a note of what to add.
    $kCaddy = Join-Path $ksrv 'Store.AppHost\Deploy\Caddyfile'
    Set-Content -Path $kCaddy -Encoding Ascii -Value @('{$STRATUM_PUBLIC_HOST} {', "`treverse_proxy {`$GATEWAY_URL}", '}')
    $monNote = Get-DotnetOutput $StratumDll deploy monitoring on --path $ksrv
    if ($monNote.Contains('no tiene la ruta de Grafana') -and -not (Get-Content $kCaddy -Raw).Contains('GRAFANA_URL')) {
        Pass 'deploy on a server: a Caddyfile of yours stays yours (a note says how to add Grafana''s route)'
    } else { Write-Host $monNote; Fail 'deploy on a server: Caddyfile of yours' }
    $khc = Get-Content $khcPath -Raw
    # The generated StratumServer and StratumDeploy, compiled and run (stand-ins for Aspire): realm, passwords, ports.
    $sdc = Join-Path $Work 'server-deploy-check'
    if (Test-Path $sdc) { Remove-Item $sdc -Recurse -Force }
    Copy-Item (Join-Path $Root 'scripts\server-deploy-check') -Destination $sdc -Recurse
    $marker = $khc.IndexOf('/// Where "aspire publish" and "aspire deploy"')
    $helpers = $khc.Substring($khc.LastIndexOf('/// <summary>', $marker))
    Set-Content -Path (Join-Path $sdc 'Generated.cs') -Value ("#nullable enable`r`n" + $helpers) -Encoding UTF8
    $sdcApp = Join-Path $Work 'server-deploy-apphost'
    if (Test-Path $sdcApp) { Remove-Item $sdcApp -Recurse -Force }
    New-Item -ItemType Directory -Path $sdcApp -Force | Out-Null
    Copy-Item (Join-Path $ksrv 'Store.AppHost\Realms') -Destination $sdcApp -Recurse
    Invoke-Dotnet build $sdc -v q -nologo
    $sdcOut = Get-DotnetOutput (Join-Path $sdc 'bin\Debug\net10.0\ServerDeployCheck.dll') $sdcApp Realms/store.json store-gateway store-spa store-scenarios
    if ($LASTEXITCODE -eq 0) {
        Pass 'deploy on a server: the generated helpers run (realm with the public address, passwords kept and private, only Caddy public)'
    } else { Write-Host $sdcOut; Fail 'deploy on a server: the generated helpers' }
    Invoke-Dotnet $StratumDll events asyncapi --path $sys
    $spec = Get-Content (Join-Path $sys 'asyncapi.yaml') -Raw
    if ($spec -like '*asyncapi: "3.1.0"*' -and $spec -like '*address: orders.order-created*' -and $spec -like '*action: receive*') {
        Pass 'AsyncAPI 3.1 exported from the event map'
    } else { Fail 'AsyncAPI export' }
    $mcpIn = @(
        '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}',
        '{"jsonrpc":"2.0","method":"notifications/initialized"}',
        '{"jsonrpc":"2.0","id":2,"method":"tools/list"}',
        '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"add_entity","arguments":{"service":"Orders","name":"Coupon","properties":"Code:string"}}}',
        '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"list_services","arguments":{}}}',
        '{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"add_relation","arguments":{"service":"Orders","entity":"Order","property":"ParentId","target":"Order","optional":true}}}'
    )
    # 'stratum mcp' logs to stderr (stdout is the protocol): Windows PowerShell turns that into an error under 'Stop'.
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $mcpOut = @($mcpIn | & dotnet $StratumDll mcp --path $sys 2>$null | ForEach-Object { "$_" }) }
    finally { $ErrorActionPreference = $eap }
    $mcpText = $mcpOut -join "`n"
    if ($mcpOut.Count -eq 5 -and $mcpText -like '*"protocolVersion":"2025-11-25"*' -and $mcpText -like '*"name":"subscribe"*' -and $mcpText -like '*"name":"add_relation"*' -and $mcpText -like '*"name":"scenario_run"*' -and $mcpText -like '*"name":"resolve_merge"*' -and $mcpText -like '*"name":"verify_generated"*' -and $mcpText -like '*"name":"set_lifecycle"*' -and $mcpText -like '*"name":"change_plan"*' -and $mcpText -like '*"name":"set_owners"*' -and $mcpText -like '*"name":"set_audit"*' -and (Get-Content (Join-Path $sys 'orders\stratum.json') -Raw) -notlike '*ParentId*' -and $mcpText -like '*"structuredContent":{"root"*' -and -not (Test-Path (Join-Path $sys 'orders\src\Orders.Api\Features\Coupons'))) {
        Pass 'MCP server: handshake, tools, plan without writing'
    } else { $mcpText | Out-String -Width 400 | Write-Host; Fail 'MCP server' }
    $legacy = Join-Path $sys 'legacy'
    Invoke-Dotnet $StratumDll new Legacy -o $legacy --package-source $Pkgs
    Invoke-Dotnet $StratumDll aspire --path $sys --name Shop
    $out = Get-DotnetOutput $StratumDll service remove $legacy --path $sys
    if ($out -notlike '*No se ha tocado nada*' -or -not (Test-Path $legacy)) { $out | Out-String -Width 400 | Write-Host; Fail 'service remove (dry run)' }
    Invoke-Dotnet $StratumDll service remove $legacy --path $sys --yes
    $appHostFiles = (Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw) + (Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw) + (Get-Content (Join-Path $sys 'Shop.slnx') -Raw)
    if (-not (Test-Path $legacy) -and $appHostFiles -notlike '*Legacy*') { Pass 'service remove: dry run first, then folder and AppHost references gone' } else { Fail 'service remove' }
    $keepDb = Get-DotnetOutput $StratumDll service remove (Join-Path $sys 'orders') --path $sys
    $dropDb = Get-DotnetOutput $StratumDll service remove (Join-Path $sys 'orders') --path $sys --drop-database
    if ($keepDb -like '*orders-db (postgres) se conserva*' -and $dropDb -like '*base de datos orders-db*' -and (Test-Path (Join-Path $sys 'orders'))) {
        Pass 'service remove --drop-database: its database goes from the server''s container (Docker or Podman), the rest stays'
    } else { $dropDb | Out-String -Width 400 | Write-Host; Fail 'service remove --drop-database' }
    $hostCode = Get-Content (Join-Path $sys 'Shop.AppHost\StratumServices.g.cs') -Raw
    $hostProj = Get-Content (Join-Path $sys 'Shop.AppHost\Shop.AppHost.csproj') -Raw
    if ($hostCode -like '*Notifications_Api*' -and $hostProj -like '*Notifications.Api.csproj*') { Pass 'a new service is added to the AppHost' } else { Fail 'new service not added' }

    Step 'stratum adopt (a system that was not made with Stratum)'
    $old = Join-Path $Work 'legacy-system'; $adw = Join-Path $Work 'adopt-ws'
    Copy-Item (Join-Path $Root 'scripts\legacy-system') $old -Recurse -Force
    New-Item -ItemType Directory -Force $adw | Out-Null
    function Get-AdoptState { (@(Get-ChildItem $old -Recurse -File | Sort-Object FullName | ForEach-Object { "$($_.FullName) $((Get-FileHash $_.FullName).Hash)" }) -join "`n") }
    $adBefore = Get-AdoptState
    $ad = Get-DotnetOutput $StratumDll adopt $old
    if ($ad -like '*3 servicios*' -and $ad -like '*Gateway (puerta de entrada)*' -and $ad -like '*Sales espera Currency en ProductPriceChanged*' -and $ad -like '*Sales escucha ProductRetired*' -and $ad -like '*ProductsApi.cs:33*' -and $ad -like '*Clients.cs:12*' -and $ad -like '*3 de 4 *') {
        Pass 'adopt: reads services, API, data and events, and says what doesn''t fit, with file and line'
    } else { Write-Host $ad; Fail 'adopt: the summary' }
    $ad = Get-DotnetOutput $StratumDll adopt $old --service Sales
    if ($ad -like '*POST /api/Orders/{id:int}/ship*' -and $ad -like '*Catalog: HTTP GET /api/products/*' -and $ad -like '*se identifican con int*') { Pass 'adopt: the detail of a service' } else { Write-Host $ad; Fail 'adopt: the detail' }
    Get-DotnetOutput $StratumDll adopt $old --save --name Store --path $adw | Out-Null
    $adIn = Get-DotnetOutput $StratumDll adopt $old --save --path $old
    if ($adIn -like '*Stratum no escribe nada en*' -and (Get-AdoptState) -eq $adBefore -and (Test-Path (Join-Path $adw 'adopted\.gitignore')) -and (Get-Content (Join-Path $adw 'adopted\Store.json') -Raw) -notlike '*not-a-secret*' -and (Get-DotnetOutput $StratumDll adopt list --path $adw) -like '*Store  3 servicios*') {
        Pass 'adopt --save: it stays in Stratum''s system, out of git and without passwords; nothing is written in the one that was read'
    } else { Write-Host $adIn; Fail 'adopt --save' }
    $adMcpIn = @(
        '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}',
        '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"adopt_suggest","arguments":{"system":"Store","service":"Sales","kind":"call","name":"POST /pickups","detail":"Catalog","file":"src/Store.Sales.API/Clients.cs","line":12,"code":"http.PostAsync(invented)","why":"x"}}}',
        '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"adopt_suggest","arguments":{"system":"Store","service":"Sales","kind":"call","name":"POST /pickups","detail":"Catalog","file":"src/Store.Sales.API/Clients.cs","line":12,"code":"public Task Collect(int order) =>","why":"x"}}}'
    )
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $adMcp = @($adMcpIn | & dotnet $StratumDll mcp --path $adw 2>$null | ForEach-Object { "$_" }) -join "`n" }
    finally { $ErrorActionPreference = $eap }
    $adAsk = Get-DotnetOutput $StratumDll adopt show Store --path $adw
    Get-DotnetOutput $StratumDll adopt accept Store IA-1 --path $adw | Out-Null
    $adYes = Get-DotnetOutput $StratumDll adopt show Store --service Sales --path $adw
    Get-DotnetOutput $StratumDll adopt refresh Store --path $adw | Out-Null
    $adAgain = Get-DotnetOutput $StratumDll adopt show Store --service Sales --path $adw
    if ($adMcp -like '*Clients.cs:12 no est*' -and $adMcp -like '*IA-1 anotada*' -and $adAsk -like '*sin aceptar (1)*' -and $adYes -like '*POST /pickups*lo dice la IA*' -and $adAgain -like '*POST /pickups*lo dice la IA*') {
        Pass 'adopt with an AI: an invented line isn''t accepted; a real one waits for a yes, and stays after reading again'
    } else { Write-Host $adMcp; Write-Host $adAsk; Write-Host $adYes; Fail 'adopt with an AI' }
    Get-DotnetOutput $StratumDll adopt remove Store --path $adw | Out-Null
    if (-not (Test-Path (Join-Path $adw 'adopted\Store.json')) -and (Test-Path (Join-Path $old 'src'))) { Pass 'adopt remove: only the reading goes' } else { Fail 'adopt remove' }

    Step 'stratum adopt copy (a service of that system, made again with Stratum)'
    $cpw = Join-Path $Work 'copy-ws'; New-Item -ItemType Directory -Force $cpw | Out-Null
    Get-DotnetOutput $StratumDll adopt $old --save --name Store --path $cpw | Out-Null
    $cp = Get-DotnetOutput $StratumDll adopt copy Store Catalog --path $cpw
    if ($cp -like '*POST /api/v1/products/{id}/change-price*' -and $cp -like '*3 hechos, 1 con la puerta hecha*' -and $cp -like '*Weight:decimal*' -and $cp -like '*CategoryId:Category*' -and $cp -like '*No se ha escrito nada*' -and -not (Test-Path (Join-Path $cpw 'catalog'))) {
        Pass 'adopt copy: how a service would be, what changes and what''s left by hand, without writing'
    } else { Write-Host $cp; Fail 'adopt copy: the plan' }
    Invoke-Dotnet $StratumDll adopt copy Store Catalog --path $cpw --package-source $Pkgs --apply
    Invoke-Dotnet $StratumDll adopt copy Store Sales --architecture vertical-slice --path $cpw --package-source $Pkgs --apply
    $cpT = Get-DotnetOutput $StratumDll adopt tasks Store Catalog --task T1 --path $cpw
    Get-DotnetOutput $StratumDll adopt tasks Store Catalog --done T1 --path $cpw | Out-Null
    $cpL = Get-DotnetOutput $StratumDll adopt tasks Store Catalog --path $cpw
    $cp2 = Get-DotnetOutput $StratumDll adopt copy Store Catalog --path $cpw --apply
    if ($cpT -like '*private static async Task<IResult> ChangePrice*' -and $cpT -like '*throw new ArgumentException*' -and $cpL -like '*1 de 1 tareas hechas*' -and $cp2 -like '*ya tiene su copia en catalog*' -and (Get-Content (Join-Path $cpw 'catalog\stratum.json') -Raw) -like '*"event": "ProductPriceChanged"*' -and (Test-Path (Join-Path $cpw 'sales\src\Sales.Api\Features\Orders\OrderEndpoints.g.cs')) -and (Get-AdoptState) -eq $adBefore) {
        Pass 'adopt copy --apply: two services, their tasks with the original code (and the rule it calls), and the original as it was'
    } else { Write-Host $cpT; Write-Host $cpL; Write-Host $cp2; Fail 'adopt copy --apply' }
    Invoke-Dotnet $StratumDll verify --path $cpw; Pass 'adopt copy: the copies are services of Stratum like any other'

    Step 'stratum process (several steps, a time limit and what is undone; and services that sign in to read others)'
    $fl = Join-Path $Work 'flows'; $flm = Join-Path $Work 'flows-mongo'; New-Item -ItemType Directory -Force $fl, $flm | Out-Null
    $flPay = Join-Path $fl 'payments'; $flOrd = Join-Path $fl 'orders'; $flTic = Join-Path $flm 'tickets'
    Invoke-Dotnet $StratumDll new Payments -o $flPay --architecture clean-ddd --auth --package-source $Pkgs
    Invoke-Dotnet $StratumDll new Orders -o $flOrd --architecture clean-ddd --auth --package-source $Pkgs
    Invoke-Dotnet $StratumDll new Tickets -o $flTic --architecture clean-ddd --auth --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Payment --path $flPay --props 'OrderId:guid, Total:decimal'
    Invoke-Dotnet $StratumDll entity operation add Payment Capture --path $flPay
    Invoke-Dotnet $StratumDll entity operation add Payment Fail --params 'Reason:string' --path $flPay
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path $flPay
    Invoke-Dotnet $StratumDll events on Payment --path $flPay
    foreach ($o in 'Capture', 'Fail') { Invoke-Dotnet $StratumDll entity operation publish Payment $o --path $flPay }
    foreach ($x in @(@($flOrd, 'Order', 'postgres'), @($flTic, 'Ticket', 'mongodb'))) {
        $at = $x[0]; $e = $x[1]
        Invoke-Dotnet $StratumDll enum add "${e}Status" --values 'Draft, Paid, Shipped, Cancelled' --path $at
        Invoke-Dotnet $StratumDll add entity $e --props "Customer:string, Total:decimal, Status:${e}Status" --db $x[2] --path $at
        foreach ($o in 'Confirm', 'Ship') { Invoke-Dotnet $StratumDll entity operation add $e $o --path $at }
        Invoke-Dotnet $StratumDll entity operation add $e Cancel --params 'Reason:string' --path $at
        Invoke-Dotnet $StratumDll entity lifecycle $e --state Status --transition 'Confirm: Draft -> Paid' --transition 'Ship: Paid -> Shipped' --transition 'Cancel: Draft, Paid -> Cancelled' --path $at
    }
    $flArgs = @('--entity', 'Order', '--step', 'Payment: 15m -> Cancel(Reason=Not paid in time)', '--step', 'Delivery: 2d',
        '--on', 'Payment: Payments.PaymentCaptured / Confirm -> Delivery', '--on', 'Payment: Payments.PaymentFailed / Cancel(Reason=Payment: {Reason}) -> cancelled',
        '--on', 'Delivery: Ship -> completed', '--on', 'Delivery: Cancel -> cancelled')
    $flNo = Get-DotnetOutput $StratumDll process set OrderFlow --path $flOrd --entity Order --step 'Payment: 15m -> Cancel' --on 'Payment: Payments.PaymentLost -> completed'
    $flNo2 = Get-DotnetOutput $StratumDll process set OrderFlow --path $flOrd --entity Order --step 'Payment: 15m -> Cancel' --on 'Payment: Confirm -> completed'
    $flSet = Get-DotnetOutput $StratumDll process set OrderFlow --path $flOrd @flArgs
    $flAgain = Get-DotnetOutput $StratumDll process set OrderFlow --path $flOrd @flArgs
    $flCode = Get-Content (Join-Path $flOrd 'src\Orders.Application\Processes\OrderFlowProcess.g.cs') -Raw
    if ($flNo -like '*no publica PaymentLost*' -and $flNo2 -like '*Cancel necesita Reason*' -and $flSet -like '*Cancel no se publica*' -and $flAgain -like '*Nada que cambiar*' `
        -and (Get-Content (Join-Path $flOrd 'stratum.json') -Raw).Contains('"handler": false') -and $flCode.Contains('new("Payment", TimeSpan.FromSeconds(900)),   // 15m') `
        -and $flCode.Contains('("Delivery", "Ship") => "completed",') -and $flCode.Contains('public sealed class OrderFlowOnPaymentFailed') `
        -and (Get-Content (Join-Path $flOrd 'src\Orders.Infrastructure\Persistence\MessagingConfiguration.g.cs') -Raw).Contains('MessagingModel.ConfigureProcesses(builder);') `
        -and -not (Test-Path (Join-Path $flOrd 'src\Orders.Application\Events'))) {
        Pass 'process set: its steps, time limits and the handlers of its events; what is missing is said before writing'
    } else { Write-Host $flNo; Write-Host $flNo2; Write-Host $flSet; Write-Host $flAgain; Fail 'process set' }
    Invoke-Dotnet $StratumDll process set TicketPayment --entity Ticket --path $flTic --step 'Payment: 1h -> Cancel(Reason=Late)' --on 'Payment: Confirm -> completed'
    Invoke-Dotnet $StratumDll spec --path $flOrd
    $flOp = Get-DotnetOutput $StratumDll entity operation remove Order Ship --path $flOrd
    $flShow = Get-DotnetOutput $StratumDll process show OrderFlow --path $flOrd
    $flRun = Get-DotnetOutput $StratumDll process running --path $fl
    $flSpec = Get-ChildItem (Join-Path $flOrd 'docs') -Recurse -File | Where-Object { [IO.File]::ReadAllText($_.FullName).Contains('## Procesos') }
    if ($flOp -like '*la usa el proceso OrderFlow*' -and $flShow -like '*si pasan 15m: Cancel(Reason=Not paid in time)*' -and $flRun -like '*Orders  http://localhost:*' -and $flSpec) {
        Pass 'process: in the specification, and an operation it uses can''t be removed'
    } else { Write-Host $flOp; Write-Host $flShow; Write-Host $flRun; Fail 'process: around it' }
    Invoke-Dotnet $StratumDll verify --path $fl; Invoke-Dotnet $StratumDll verify --path $flm
    # A copy of a service that asks to sign in: the one that reads it has its own client in the system's Keycloak.
    Invoke-Dotnet $StratumDll replica add $flPay Payment --fields 'OrderId, Total' --path $flOrd
    Invoke-Dotnet $StratumDll aspire --name Flow --path $fl
    Invoke-Dotnet $StratumDll gateway on bff --path $fl
    Invoke-Dotnet $StratumDll identity keycloak --path $fl
    Invoke-Dotnet $StratumDll deploy add docker --public-url https://1-2-3-4.sslip.io --path $fl
    $flAh = Get-Content (Join-Path $fl 'Flow.AppHost\StratumServices.g.cs') -Raw
    if ($flAh.Contains('.WithEnvironment("ServiceIdentity__ClientId", "flow-service-orders")') -and $flAh.Contains('server.Secret("flow-service-orders")') -and -not $flAh.Contains('flow-service-payments') `
        -and (Get-Content (Join-Path $fl 'Flow.AppHost\Realms\flow.json') -Raw).Contains('"serviceAccountsEnabled": true') `
        -and (Get-Content (Join-Path $flOrd 'src\Orders.Api\StratumWiring.g.cs') -Raw).Contains('AddHttpClient(ReplicaLoading.HttpClientName).AddServiceIdentity()')) {
        Pass 'a copy of a service with sign-in: its reader has its own client in Keycloak, only for that service'
    } else { Fail 'services that sign in to read others' }
    $flc = Join-Path $Work 'flows-deploy-check'; $fla = Join-Path $Work 'flows-deploy-apphost'
    New-Item -ItemType Directory -Path $fla -Force | Out-Null
    Copy-Item (Join-Path $Root 'scripts\server-deploy-check') -Destination $flc -Recurse
    Copy-Item (Join-Path $fl 'Flow.AppHost\Realms') -Destination $fla -Recurse
    $flHelpers = $flAh.Substring($flAh.LastIndexOf('/// <summary>', $flAh.IndexOf('/// Where "aspire publish" and "aspire deploy"')))
    Set-Content -Path (Join-Path $flc 'Generated.cs') -Value ("#nullable enable`r`n" + $flHelpers) -Encoding UTF8
    Invoke-Dotnet build $flc -v q -nologo
    $flOut = Get-DotnetOutput (Join-Path $flc 'bin\Debug\net10.0\ServerDeployCheck.dll') $fla Realms/flow.json flow-gateway flow-spa flow-scenarios
    if ($LASTEXITCODE -eq 0 -and $flOut -like '*services (1)*') {
        Pass 'on the server: the services'' clients with its secrets, and the script that makes them in a Keycloak already running'
    } else { Write-Host $flOut; Fail 'on the server: the services'' clients' }

    Step 'stratum access (who can do what: by roles, only with their own, without signing in)'
    $ac = Join-Path $Work 'access'; New-Item -ItemType Directory -Force $ac | Out-Null
    $acP = Join-Path $ac 'players'; $acB = Join-Path $ac 'bookings'
    Invoke-Dotnet $StratumDll new Players -o $acP --architecture vertical-slice --auth --package-source $Pkgs
    Invoke-Dotnet $StratumDll new Bookings -o $acB --architecture clean-ddd --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Player --props 'Name:string, Email:string, Level:int?' --path $acP
    Invoke-Dotnet $StratumDll messaging on --broker kafka --path $acP
    Invoke-Dotnet $StratumDll events on Player --path $acP
    Invoke-Dotnet $StratumDll add entity Court --props 'Name:string' --path $acB
    Invoke-Dotnet $StratumDll replica add $acP Player --fields Name --path $acB
    Invoke-Dotnet $StratumDll add entity Booking --props 'Reference:string, Price:decimal, CourtId:Court, PlayerId:Player' --path $acB
    foreach ($o in 'Cancel', 'Refund') { Invoke-Dotnet $StratumDll entity operation add Booking $o --path $acB }
    # Like a service from before 1.2: a CreateAuthenticatedClient of its own in ApiFactory.cs, that has to keep doing everything.
    $acFactory = Join-Path $acB 'tests\Bookings.Api.Tests\ApiFactory.cs'
    $acOwn = '    public HttpClient CreateAuthenticatedClient(string user = "test-user") { var client = CreateClient(); client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, user); return client; }' + "`n`n"
    [System.IO.File]::WriteAllText($acFactory, [System.IO.File]::ReadAllText($acFactory).Replace('    protected override void ConfigureWebHost', $acOwn + '    protected override void ConfigureWebHost'))
    Invoke-Dotnet $StratumDll aspire --name Padel --path $ac
    Invoke-Dotnet $StratumDll gateway on bff --path $ac
    Invoke-Dotnet $StratumDll identity keycloak --path $ac
    Invoke-Dotnet $StratumDll backoffice on --path $ac
    $acNo = Get-DotnetOutput $StratumDll access set Booking read --own customer --path $acB
    $acNo2 = Get-DotnetOutput $StratumDll access set Booking create --public --path $acB
    $acNo3 = Get-DotnetOutput $StratumDll access owner Booking CourtId --path $acB
    $acOwner = Get-DotnetOutput $StratumDll access owner Booking --path $acB
    Invoke-Dotnet $StratumDll access set Booking all --roles employee --path $acB
    $acSet = Get-DotnetOutput $StratumDll access set Booking 'read,create,Cancel' --roles employee --own customer --owner PlayerId.Email --path $acB
    $acAgain = Get-DotnetOutput $StratumDll access set Booking 'read,create,Cancel' --roles employee --own customer --path $acB
    Invoke-Dotnet $StratumDll access set Court read --public --path $acB
    Invoke-Dotnet $StratumDll access set Court 'create,update,delete' --roles employee --path $acB
    Invoke-Dotnet $StratumDll access owner Player Email --path $acP
    Invoke-Dotnet $StratumDll access set Player all --roles employee --path $acP
    Invoke-Dotnet $StratumDll access set Player 'read,create,update' --roles employee --own customer --path $acP
    if ($acNo -like '*falta decir de qui*es cada Booking*' -and $acNo2 -like '*solo se puede leer*' -and $acNo3 -like '*no puede decir de qui*' -and $acOwner.Contains('PlayerId.Email (email)') `
        -and $acSet.Contains('La copia de Player (Players) trae ahora') -and $acSet.Contains('customer (solo lo suyo)') -and $acSet -like '*Price: lo que no deba elegir*' -and $acAgain -like '*Nada que cambiar*') {
        Pass 'access set: what''s missing is said before writing, and the copy of another service brings the address of its person'
    } else { $acNo; $acNo2; $acNo3; $acOwner; $acSet; $acAgain; Fail 'access set' }
    $acF = Join-Path $acB 'src\Bookings.Api\Features'
    $acRules = Get-Content (Join-Path $acF 'Bookings\BookingAccess.g.cs') -Raw
    $acEnd = Get-Content (Join-Path $acF 'Bookings\BookingEndpoints.g.cs') -Raw
    if ($acRules.Contains('CanCancel { get; } = new() { All = ["employee"], Own = ["customer"] };') -and $acRules.Contains('PlayerReplicas.Where(r => r.Email.ToLower() == value)') `
        -and $acEnd.Contains('.AllowList(BookingAccess.Read, BookingAccess.Owner)') -and $acEnd.Contains('.AllowByDefault(BookingAccess.Update.OnlyAll())') `
        -and (Get-Content (Join-Path $acF 'Bookings\BookingOperationEndpoints.g.cs') -Raw).Contains('Refund).WithName("RefundBooking").Allow(BookingAccess.CanRefund);') `
        -and (Get-Content (Join-Path $acB 'src\Bookings.Infrastructure\Persistence\Bookings\BookingLister.g.cs') -Raw).Contains('mine.Contains(e.PlayerId)') `
        -and (Get-Content (Join-Path $acF 'Courts\CourtAccess.g.cs') -Raw).Contains('Read { get; } = new() { Public = true };') `
        -and (Get-Content (Join-Path $acB 'stratum.json') -Raw).Contains('"auth": true') `
        -and (Get-Content (Join-Path $acB 'tests\Bookings.Api.Tests\Features\BookingEndpointsTests.Access.g.cs') -Raw).Contains('EachOneOnlySeesTheirs') `
        -and (Get-Content (Join-Path $acB 'tests\Bookings.Api.Tests\Features\CourtEndpointsTests.Access.g.cs') -Raw).Contains('AnyoneCanReadThem')) {
        Pass 'access: checked before each endpoint''s code, in its lists too, with their tests; a public read needs no session'
    } else { Fail 'access: the generated code' }
    $acBo = Get-DotnetOutput $StratumDll access backoffice employee --path $ac
    $acAuth = Get-DotnetOutput $StratumDll feature off auth --path $acB
    Invoke-Dotnet $StratumDll entity operation remove Booking Refund --path $acB
    $acRealm = Get-Content (Join-Path $ac 'Padel.AppHost\Realms\padel.json') -Raw | ConvertFrom-Json
    $acDemo = $acRealm.users | Where-Object { $_.username -eq 'demo' }; $acCustomer = $acRealm.users | Where-Object { $_.username -eq 'customer' }
    $acClient = $acRealm.clients | Where-Object { $_.clientId -eq 'padel-service-bookings' }
    $acGw = Get-Content (Join-Path $ac 'Padel.Gateway\GatewayWiring.g.cs') -Raw
    if ($acBo -like '*entra solo: employee*' -and $acAuth -like '*tiene permisos*' -and -not (Get-Content (Join-Path $acB 'stratum.json') -Raw).Contains('Refund') `
        -and $acGw.Contains('BackofficeRoles = ["employee"];') -and $acGw.Contains('FrontendCookies(') `
        -and (Get-Content (Join-Path $ac 'Padel.Backoffice\src\stratum\model.g.ts') -Raw).Contains('"history": [') `
        -and (($acRealm.roles.realm | ForEach-Object { $_.name }) -join ',') -eq 'customer,employee' -and $acDemo.realmRoles -contains 'employee' -and $acDemo.realmRoles -notcontains 'customer' `
        -and $acCustomer.realmRoles -contains 'customer' -and @($acClient.protocolMappers | Where-Object { $_.name -eq 'stratum-service' }).Count -eq 1) {
        Pass 'access: the backoffice only for its roles, the roles in Keycloak with someone to try each one, and an operation that goes takes its own'
    } else { $acBo; $acAuth; Fail 'access: around the services' }
    Invoke-Dotnet $StratumDll aspire --name Padel --path $ac   # the backoffice's pages follow the services
    Invoke-Dotnet $StratumDll spec --path $acB
    $acList = Get-DotnetOutput $StratumDll access --path $ac
    $acPlan = Get-DotnetOutput $StratumDll access set Booking delete --roles admin --dry-run --path $acB
    if ($acList -like '*ver: cualquiera, sin iniciar*' -and $acList.Contains('Backoffice: employee') -and $acPlan.Contains('borrar: admin') -and -not (Get-Content (Join-Path $acB 'stratum.json') -Raw).Contains('"admin"') `
        -and @(Get-ChildItem (Join-Path $acB 'docs') -Recurse -Filter *.md | Where-Object { (Get-Content $_.FullName -Raw).Contains('### Permisos') }).Count -gt 0) {
        Invoke-Dotnet $StratumDll verify --path $ac
        Pass 'access: in the specification, and a plan before writing'
    } else { $acList; $acPlan; Fail 'access: around it' }

    Step 'stratum web (the public web, designed with Lienzo; and customers that register)'
    # A stand-in for Lienzo: what matters here is when Stratum asks for the code. The real one builds the web below (it needs nuget.org).
    $wb = Join-Path $Work 'web'; $wbl = Join-Path $Work 'web-lienzo'
    Copy-Item $ac -Destination $wb -Recurse
    New-Item -ItemType Directory -Force (Join-Path $wbl 'code') | Out-Null
    if ($env:OS -eq 'Windows_NT') {
        Set-Content -Path (Join-Path $wbl 'lienzo.cmd') -Encoding Ascii -Value @('@echo off', 'if "%~1"=="--version" type "%~dp0version.txt"', 'if "%~1"=="--version" exit /b 0',
            'if "%~3"=="--paginas" type "%~dp0pages.json"', 'if "%~3"=="--paginas" exit /b 0',
            'if "%~3"=="--crear" copy /y "%~4" "%~dp0plan.json" >nul', 'if "%~3"=="--crear" copy /y "%~dp0after.json" "%~dp0pages.json" >nul', 'if "%~3"=="--crear" exit /b 0',
            'if not exist "%~2\Lienzo" mkdir "%~2\Lienzo"', 'copy /y "%~dp0code\*" "%~2\Lienzo" >nul', 'copy /y "%~2\diseno\datos.json" "%~dp0last.json" >nul', 'exit /b 0')
    } else {
        [System.IO.File]::WriteAllText((Join-Path $wbl 'lienzo'), "#!/usr/bin/env bash`nhere=`"`$(dirname `"`$0`")`"`nif [[ `"`$1`" == --version ]]; then cat `"`$here/version.txt`"; exit 0; fi`nif [[ `"`$3`" == --paginas ]]; then cat `"`$here/pages.json`"; exit 0; fi`nif [[ `"`$3`" == --crear ]]; then cp `"`$4`" `"`$here/plan.json`"; cp `"`$here/after.json`" `"`$here/pages.json`"; exit 0; fi`nmkdir -p `"`$2/Lienzo`"; cp `"`$here`"/code/* `"`$2/Lienzo/`"; cp `"`$2/diseno/datos.json`" `"`$here/last.json`"`n")
        & chmod +x (Join-Path $wbl 'lienzo')
    }
    $wbHome = '{"id":"p1","nombre":"Padel","titulo":"Padel","ruta":"/","soloSesion":false,"enMenu":true,"datos":[],"avisos":["Texto de ejemplo"]}'
    Set-Content -Path (Join-Path $wbl 'pages.json') -Encoding Ascii -Value ('{"version":1,"paginas":[' + $wbHome + ']}')
    Set-Content -Path (Join-Path $wbl 'after.json') -Encoding Ascii -Value ('{"version":1,"paginas":[' + $wbHome + ',{"id":"p2","nombre":"Mis reservas","titulo":"Mis reservas","ruta":"/mis-reservas","soloSesion":true,"enMenu":true,"datos":[{"datos":"Bookings.Booking","uso":"lista"}],"avisos":[]}]}')
    Set-Content -Path (Join-Path $wbl 'code\Lienzo.props') -Encoding Ascii -Value '<Project />'
    Set-Content -Path (Join-Path $wbl 'code\archivos.txt') -Encoding Ascii -Value 'Lienzo/Arranque.cs', 'Lienzo/Lienzo.props'
    Set-Content -Path (Join-Path $wbl 'code\Arranque.cs') -Encoding Ascii -Value @('namespace Padel.Web.Lienzo;', '', 'public static class Arranque', '{',
        '    public static WebApplicationBuilder AddLienzo(this WebApplicationBuilder builder) => builder;', '',
        '    public static WebApplication UseLienzo(this WebApplication app) { app.MapGet("/", () => "web"); return app; }', '}')
    $wbPath = $env:PATH
    try {
        $env:PATH = $wbl + [System.IO.Path]::PathSeparator + $env:PATH
        $wbProject = Join-Path $wb 'Padel.AppHost\Padel.AppHost.csproj'
        Set-Content -Path (Join-Path $wbl 'version.txt') -Encoding Ascii -Value '0.2.0'
        $wbNo = Get-DotnetOutput $StratumDll web on --path $wb
        if ($wbNo.Contains('Hace falta Lienzo 0.3.0') -and -not (Test-Path (Join-Path $wb 'Padel.Web')) -and -not (Get-Content $wbProject -Raw).Contains('StratumWeb')) {
            Pass 'web: without a Lienzo that can, it says what to install and nothing is written'
        } else { $wbNo; Fail 'web: without Lienzo' }
        Set-Content -Path (Join-Path $wbl 'version.txt') -Encoding Ascii -Value '0.3.0'
        $wbOn = Get-DotnetOutput $StratumDll web on --path $wb
        $wbStatus = Get-DotnetOutput $StratumDll web --path $wb
        $wbDataFile = Join-Path $wb 'Padel.Web\diseno\datos.json'; $wbAhFile = Join-Path $wb 'Padel.AppHost\StratumServices.g.cs'
        $wbAh = Get-Content $wbAhFile -Raw
        $wbData = [System.IO.File]::ReadAllText($wbDataFile) | ConvertFrom-Json
        $wbE = @{}; foreach ($s in $wbData.servicios) { foreach ($e in $s.entidades) { $wbE[$e.nombre] = $e } }
        function Get-WebField($entity, $name) { $entity.campos | Where-Object { $_.nombre -eq $name } }
        if ($wbOn.Contains('web Padel.Web, servida por el gateway') -and $wbStatus.Contains('puede usar 3 entidad(es) de 2 servicio(s)') -and (Test-Path (Join-Path $wb 'Padel.Web\Lienzo\Arranque.cs')) `
            -and $wbAh.Contains('WithEnvironment("Services__Bookings", bookings.GetEndpoint("http"))') -and $wbAh.Contains('systemGateway.WithEnvironment("Gateway__Frontend__Url", systemWeb.GetEndpoint("http"));') `
            -and $wbAh.Contains('systemWeb.WaitFor(localKeycloak)') -and (Get-Content (Join-Path $wb 'Padel.slnx') -Raw).Contains('Padel.Web/Padel.Web.csproj') `
            -and $wbData.sesion -eq 'gateway' -and $wbE['Court'].publica -and ($wbE['Court'].roles.crear -join ',') -eq 'employee' -and -not $wbE['Booking'].publica `
            -and ($wbE['Booking'].roles.Cancel -join ',') -eq 'employee,customer' -and (($wbE['Booking'].operaciones | ForEach-Object { $_.ruta }) -join ',') -eq 'cancel' `
            -and (Get-WebField $wbE['Booking'] 'playerId').referencia -eq 'Players.Player' -and (Get-WebField $wbE['Booking'] 'courtId').referencia -eq 'Bookings.Court' `
            -and (Get-WebField $wbE['Player'] 'email').deSesion -eq 'email' -and (Get-WebField $wbE['Player'] 'level').tipo -eq 'entero') {
            Pass 'web: its data say what there is and who can do what, and the gateway serves it with the rest of the system'
        } else { $wbOn; $wbStatus; Get-Content $wbDataFile -Raw; Fail 'web: on' }
        $wbRealmFile = Join-Path $wb 'Padel.AppHost\Realms\padel.json'
        $wbNo = Get-DotnetOutput $StratumDll identity registration on --role employee --path $wb
        $wbReg = Get-DotnetOutput $StratumDll identity registration on --path $wb
        $wbRealm = Get-Content $wbRealmFile -Raw | ConvertFrom-Json
        $wbDefault = $wbRealm.roles.realm | Where-Object { $_.name -eq 'default-roles-padel' }
        if ($wbNo.Contains('no se le puede dar a quien se registre') -and $wbReg.Contains('abierto, con el rol customer') -and $wbRealm.registrationAllowed -and $wbRealm.verifyEmail `
            -and (Get-Content $wbAhFile -Raw).Contains('AddContainer("mail", "axllent/mailpit"') -and $wbRealm.defaultRole.name -eq 'default-roles-padel' `
            -and $wbDefault.composites.realm -contains 'customer' -and $wbDefault.composites.realm -notcontains 'employee' -and $wbRealm.smtpServer.host -eq 'mail') {
            Pass 'registration: customers make their account with a role that only sees what''s theirs, once their address is checked'
        } else { $wbNo; $wbReg; Fail 'registration' }
        $wbB = Join-Path $wb 'bookings'
        Invoke-Dotnet $StratumDll add entity Note --props 'Text:string' --path $wbB
        Invoke-Dotnet $StratumDll rule set Note.Text --max-length 1000 --path $wbB
        $wbNote = Get-DotnetOutput $StratumDll aspire --path $wb
        $wbClose = Get-DotnetOutput $StratumDll identity registration off --path $wb
        $wbNo = Get-DotnetOutput $StratumDll identity registration on --path $wb
        $wbRealmText = Get-Content $wbRealmFile -Raw
        if ($wbNote -like '*registro*abierto y Bookings.Note no tiene permisos*' -and $wbClose.Contains('registro de clientes cerrado') -and $wbNo.Contains('lo que no tiene permisos: Bookings.Note') `
            -and $wbRealmText.Contains('"registrationAllowed": false') -and -not $wbRealmText.Contains('smtpServer') -and -not (Get-Content $wbAhFile -Raw).Contains('"mail"') `
            -and (Get-Content (Join-Path $wbl 'last.json') -Raw).Contains('"nombre": "Note"') -and (Get-Content $wbDataFile -Raw).Contains('"tipo": "textoLargo"')) {
            Pass 'registration: not while something has no permissions; and the web''s code follows the services'
        } else { $wbNote; $wbClose; $wbNo; Fail 'registration with something open' }
        Invoke-Dotnet $StratumDll access set Note all --roles employee --path $wbB
        Invoke-Dotnet $StratumDll identity registration on --path $wb
        # 1.9: the pages it needs, proposed from the permissions; Lienzo is asked for them with names in Spanish.
        $wbPages = Get-DotnetOutput $StratumDll web pages --path $wb
        $wbNo = Get-DotnetOutput $StratumDll web pages add Nada --path $wb
        $wbAdd = Get-DotnetOutput $StratumDll web pages add Booking --title 'Reserva tu pista' --path $wb
        $wbThen = Get-DotnetOutput $StratumDll web pages --path $wb
        $wbPlan = [System.IO.File]::ReadAllText((Join-Path $wbl 'plan.json')) | ConvertFrom-Json
        $wbGroup = @($wbPlan.grupos)[0]
        $wbNames = (([System.IO.File]::ReadAllText((Join-Path $wbB 'stratum.json')) | ConvertFrom-Json).entities | Where-Object { $_.name -eq 'Booking' }).backoffice.labels
        $wbData = [System.IO.File]::ReadAllText($wbDataFile) | ConvertFrom-Json
        $wbBooking = $wbData.servicios | ForEach-Object { $_.entidades } | Where-Object { $_.nombre -eq 'Booking' }
        if ($wbPages -like '*Texto de ejemplo*Bookings.Court: *Pistas*Bookings.Booking: *Mis reservas*Reservar*(cada cliente, lo suyo)*Players.Player: *Mis datos*No se proponen*Bookings.Note*solo employee*' `
            -and $wbNo -like "*No hay ninguna entidad 'Nada'*" -and $wbAdd -like '*1 p*gina(s) nueva(s)*' -and -not $wbThen.Contains('Bookings.Booking:') `
            -and $wbPlan.inicio.titulo -eq 'Reserva tu pista' -and $wbPlan.inicio.boton -eq 'Bookings.Booking' -and @($wbPlan.grupos).Count -eq 1 -and $wbGroup.titulo -eq 'Mis reservas' -and $wbGroup.crear -eq 'Reservar' `
            -and -not $wbGroup.cambiar -and ($wbGroup.operaciones -join ',') -eq 'Cancel' -and $wbGroup.antes -eq 'Players.Player' -and $wbGroup.ocultos -contains 'createdAt' `
            -and $wbNames.Booking -eq 'Reserva' -and $wbNames.CourtId -eq 'Pista' -and $wbNames.Cancel -eq 'Cancelar' -and $wbBooking.plural -eq 'Reservas' `
            -and @($wbBooking.operaciones)[0].etiqueta -eq 'Cancelar' -and (Get-WebField $wbBooking 'playerId').obligatorio) {
            Pass 'web pages: proposed from who can do what, made by Lienzo, and named in Spanish'
        } else { $wbPages; $wbNo; $wbAdd; Get-Content (Join-Path $wbl 'plan.json') -Raw; Fail 'web pages' }
        $wbNo = Get-DotnetOutput $StratumDll backoffice entity Booking --label 'Nada.Uno=Dos' --path $wb
        Invoke-Dotnet $StratumDll backoffice entity Booking --label 'Cancel=Anular' --path $wb
        if ($wbNo -like '*es para los valores de una enumeraci*' -and (Get-Content $wbDataFile -Raw).Contains('"etiqueta": "Anular"') -and (Get-Content (Join-Path $wb 'Padel.Backoffice\src\stratum\model.g.ts') -Raw).Contains('"label": "Anular"')) {
            Pass 'web pages: an operation is called what you say, on the web and in the backoffice'
        } else { $wbNo; Fail 'labels of operations' }
        Invoke-Dotnet $StratumDll deploy add docker --public-url https://1-2-3-4.sslip.io --path $wb
        $wbc = Join-Path $Work 'web-deploy-check'; $wba = Join-Path $Work 'web-deploy-apphost'
        New-Item -ItemType Directory -Path $wba -Force | Out-Null
        Copy-Item (Join-Path $Root 'scripts\server-deploy-check') -Destination $wbc -Recurse
        Copy-Item (Join-Path $wb 'Padel.AppHost\Realms') -Destination $wba -Recurse
        $wbAh = Get-Content $wbAhFile -Raw
        $wbHelpers = $wbAh.Substring($wbAh.LastIndexOf('/// <summary>', $wbAh.IndexOf('/// Where "aspire publish" and "aspire deploy"')))
        Set-Content -Path (Join-Path $wbc 'Generated.cs') -Value ("#nullable enable`r`n" + $wbHelpers) -Encoding UTF8
        Invoke-Dotnet build $wbc -v q -nologo
        $wbOut = Get-DotnetOutput (Join-Path $wbc 'bin\Debug\net10.0\ServerDeployCheck.dll') $wba Realms/padel.json padel-gateway padel-spa padel-scenarios
        if ($LASTEXITCODE -eq 0 -and $wbOut.Contains('customers (on)') -and $wbOut.Contains('keeps the keys of its forms in a volume') `
            -and (Get-Content (Join-Path $wba '.deploy\registration.txt') -Raw).Trim() -eq 'on customer') {
            Pass 'web on the server: its keys out of the container, and the registration closed until Keycloak can send emails'
        } else { $wbOut; Fail 'web on the server' }
        Invoke-Dotnet $StratumDll verify --path $wb
        [System.IO.File]::WriteAllText($wbDataFile, [System.IO.File]::ReadAllText($wbDataFile).Replace('"Courts"', '"Pistas"'))
        $wbNo = Get-DotnetOutput $StratumDll verify --path $wb
        Invoke-Dotnet $StratumDll web update --path $wb
        Invoke-Dotnet $StratumDll verify --path $wb
        Invoke-Dotnet $StratumDll web off --path $wb
        $wbGone = -not (Get-Content $wbAhFile -Raw).Contains('Padel_Web') -and -not (Get-Content (Join-Path $wb 'Padel.slnx') -Raw).Contains('Padel.Web') -and -not (Get-Content $wbProject -Raw).Contains('Padel.Web') -and (Test-Path $wbDataFile)
        Invoke-Dotnet $StratumDll web on --path $wb
        if ($wbNo.Contains('Padel.Web/diseno/datos.json: no corresponde') -and $wbGone -and (Get-Content $wbAhFile -Raw).Contains('Padel_Web')) {
            Pass 'web: verify checks its data, off keeps your design, and on brings it back'
        } else { $wbNo; Fail 'web: verify, off and on' }
    } finally { $env:PATH = $wbPath }

    Step 'Teams: stratum merge (two branches changing the same system)'
    $mrg = Join-Path $Work 'merge'
    New-Item -ItemType Directory -Path $mrg | Out-Null
    function Invoke-Git([string]$dir) {
        $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        try { $out = & git -C $dir -c user.email=smoke@stratum -c user.name=smoke -c init.defaultBranch=main -c core.autocrlf=false @args 2>&1 | ForEach-Object { "$_" } }
        finally { $ErrorActionPreference = $eap }
        return ($out -join "`n")
    }
    function Get-Unmerged([string]$dir) { (Invoke-Git $dir diff --name-only --diff-filter=U).Trim() }
    function Invoke-Ana([string]$dir, [string]$orderProps = 'Number:string, Total:decimal, Notes:string?') {
        Invoke-Dotnet $StratumDll add entity Product --path (Join-Path $dir 'orders') --props 'Name:string, Price:decimal'
        Invoke-Dotnet $StratumDll entity update Order --path (Join-Path $dir 'orders') --props $orderProps
        Invoke-Dotnet $StratumDll enum add OrderStatus --values 'Draft, Confirmed' --path (Join-Path $dir 'orders')
        Invoke-Dotnet $StratumDll new Payments -o (Join-Path $dir 'payments') --package-source $Pkgs
        Invoke-Dotnet $StratumDll aspire --path $dir --name Shop
    }
    function Invoke-Luis([string]$dir, [string]$orderProps = 'Code:string, Total:decimal, Priority:int') {
        Invoke-Dotnet $StratumDll add entity Shipment --path (Join-Path $dir 'orders') --props 'Carrier:string'
        Invoke-Dotnet $StratumDll entity update Order --path (Join-Path $dir 'orders') --props $orderProps --rename Number=Code
        Invoke-Dotnet $StratumDll entity operation add Order Cancel --params 'Reason:string' --path (Join-Path $dir 'orders')
        Invoke-Dotnet $StratumDll enum add Carrier --values 'Ups, Dhl' --path (Join-Path $dir 'orders')
        Invoke-Dotnet $StratumDll new Shipping -o (Join-Path $dir 'shipping') --package-source $Pkgs
        Invoke-Dotnet $StratumDll aspire --path $dir --name Shop
    }
    function Get-Tree([string]$dir) {
        $full = (Resolve-Path $dir).Path
        Get-ChildItem $full -Recurse -File -Force | Where-Object { $_.FullName -notmatch '[\\/]\.git([\\/]|$)' } |
            ForEach-Object {
                # Line endings aside (git may check files out with CRLF): the same text is the same file.
                $text = [IO.File]::ReadAllText($_.FullName).Replace("`r`n", "`n")
                $hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($text)))
                $_.FullName.Substring($full.Length) + ' ' + $hash
            } | Sort-Object
    }
    Invoke-Dotnet $StratumDll new Orders -o (Join-Path $mrg 'orders') --architecture clean-ddd --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Order --path (Join-Path $mrg 'orders') --props 'Number:string, Total:decimal'
    Invoke-Dotnet $StratumDll new Catalog -o (Join-Path $mrg 'catalog') --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Item --path (Join-Path $mrg 'catalog') --props 'Name:string'
    Invoke-Dotnet $StratumDll aspire --path $mrg --name Shop
    Invoke-Git $mrg init -q | Out-Null; Invoke-Git $mrg add -A | Out-Null; Invoke-Git $mrg commit -qm base | Out-Null
    Invoke-Git $mrg checkout -qb ana | Out-Null; Invoke-Ana $mrg; Invoke-Git $mrg add -A | Out-Null; Invoke-Git $mrg commit -qm ana | Out-Null
    Invoke-Git $mrg checkout -q main | Out-Null; Invoke-Git $mrg checkout -qb luis | Out-Null; Invoke-Luis $mrg; Invoke-Git $mrg add -A | Out-Null; Invoke-Git $mrg commit -qm luis | Out-Null
    Invoke-Git $mrg checkout -q ana | Out-Null
    Invoke-Git $mrg merge -q luis -m 'merge luis' | Out-Null
    $mrgConflicts = @((Get-Unmerged $mrg) -split "`n" | Where-Object { $_ }).Count
    $mrgOut = Get-DotnetOutput $StratumDll merge --path $mrg
    $mrgCode = $LASTEXITCODE
    # What both changes give applied one after the other: the merge has to be exactly that.
    $truth = Join-Path $Work 'merge-truth'
    Invoke-Git $mrg worktree add -q $truth main | Out-Null
    Invoke-Ana $truth; Invoke-Luis $truth 'Code:string, Total:decimal, Notes:string?, Priority:int'
    $markers = @(Get-ChildItem $mrg -Recurse -File | Where-Object { $_.FullName -notmatch '[\\/]\.git[\\/]' } | Select-String -Pattern '^(<<<<<<<|>>>>>>>) ' -List)
    $treeDiff = @(Compare-Object (Get-Tree $truth) (Get-Tree $mrg))
    if ($mrgConflicts -gt 10 -and $mrgCode -eq 0 -and -not (Get-Unmerged $mrg) -and $markers.Count -eq 0 -and $treeDiff.Count -eq 0 `
        -and $mrgOut.Contains('sistema regenerado con 4 servicio')) {
        Invoke-Git $mrg commit -qm 'merge luis' | Out-Null
        Pass "merge: $mrgConflicts files in conflict (models, generated code, AppHost, .slnx) resolved, the same as both changes one after the other"
    } else { $mrgOut | Out-String -Width 400 | Write-Host; $treeDiff | Select-Object -First 10 | Out-String -Width 400 | Write-Host; Fail 'stratum merge' }
    Invoke-Git $mrg worktree remove --force $truth | Out-Null
    # The same thing changed differently: it stops and says what to decide; --prefer decides.
    $orders = Join-Path $mrg 'orders'
    Invoke-Git $mrg checkout -qb p1 | Out-Null; Invoke-Dotnet $StratumDll entity update Product --path $orders --props 'Name:string, Price:int'; Invoke-Git $mrg commit -qam p1 | Out-Null
    Invoke-Git $mrg checkout -q ana | Out-Null; Invoke-Git $mrg checkout -qb p2 | Out-Null; Invoke-Dotnet $StratumDll entity update Product --path $orders --props 'Name:string, Price:long'; Invoke-Git $mrg commit -qam p2 | Out-Null
    Invoke-Git $mrg checkout -q p1 | Out-Null; Invoke-Git $mrg merge -q p2 -m p2 | Out-Null
    $mrgOut = Get-DotnetOutput $StratumDll merge --path $mrg
    $mrgCode = $LASTEXITCODE
    $stillConflicted = [bool](Get-Unmerged $mrg)
    $preferOut = Get-DotnetOutput $StratumDll merge --prefer theirs --path $mrg
    $preferCode = $LASTEXITCODE
    if ($mrgCode -eq 1 -and $mrgOut.Contains('entities[Product].properties[Price].type: HEAD "int"') -and $stillConflicted `
        -and $preferCode -eq 0 -and -not (Get-Unmerged $mrg) `
        -and (Get-Content (Join-Path $orders 'src\Orders.Domain\Products\Product.g.cs') -Raw) -like '*public long Price*') {
        Invoke-Git $mrg commit -qm p2 | Out-Null
        Pass 'merge: the same property changed differently in both branches stops with what to decide; --prefer theirs decides'
    } else { $mrgOut | Out-String -Width 400 | Write-Host; $preferOut | Out-String -Width 400 | Write-Host; Fail 'stratum merge with a model conflict' }
    Invoke-Git $mrg checkout -q ana | Out-Null

    Step 'stratum verify (the generated code is what the models generate)'
    $vf = Join-Path $Work 'verify'
    Invoke-Dotnet $StratumDll new Orders -o (Join-Path $vf 'orders') --architecture clean-ddd --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Order --path (Join-Path $vf 'orders') --props 'Number:string, Total:decimal'
    Invoke-Dotnet $StratumDll new Catalog -o (Join-Path $vf 'catalog') --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Item --path (Join-Path $vf 'catalog') --props 'Name:string'
    Invoke-Dotnet $StratumDll aspire --path $vf --name Shop
    Invoke-Dotnet $StratumDll backoffice on --path $vf
    $vfOut = Get-DotnetOutput $StratumDll verify --path $vf
    $vfCode = $LASTEXITCODE
    $ci = Get-Content (Join-Path $vf 'orders\.github\workflows\ci.yml') -Raw
    if ($vfCode -eq 0 -and ([regex]::Matches($vfOut, 'el codigo generado es el de su modelo'.Replace('codigo', 'c.digo'))).Count -eq 3 `
        -and (Get-Content (Join-Path $vf '.gitattributes') -Raw) -like '*linguist-generated=true*' `
        -and (Get-Content (Join-Path $vf 'orders\.gitattributes') -Raw) -like '*.g.cs *linguist-generated=true*' `
        -and $ci.Contains('"$RUNNER_TEMP/stratum/stratum" verify') -and $ci.Contains('jq -r .stratumVersion stratum.json')) {
        Pass 'verify: a system just generated matches its models (services, AppHost, gateway, backoffice); .gitattributes folds the generated; the CI runs verify'
    } else { $vfOut | Out-String -Width 400 | Write-Host; Fail 'stratum verify on a clean system' }
    $orderG = Join-Path $vf 'orders\src\Orders.Domain\Orders\Order.g.cs'
    $text = [IO.File]::ReadAllText($orderG)
    $at = $text.IndexOf('public ')
    [IO.File]::WriteAllText($orderG, $text.Substring(0, $at) + 'public /* a mano */ ' + $text.Substring($at + 7))
    Copy-Item $orderG (Join-Path $vf 'orders\src\Orders.Domain\Orders\Old.g.cs')
    $catalogJson = Join-Path $vf 'catalog\stratum.json'
    $model = Get-Content $catalogJson -Raw
    [IO.File]::WriteAllText($catalogJson, $model.Replace('"name": "Name",', '"name": "Code", "type": "string" }, { "name": "Name",'))
    $vfOut = Get-DotnetOutput $StratumDll verify --path $vf
    $vfCode = $LASTEXITCODE
    $vfFix = Get-DotnetOutput $StratumDll verify --fix --path $vf
    $vfFixed = $LASTEXITCODE
    $null = Get-DotnetOutput $StratumDll verify --path $vf
    $vfAgain = $LASTEXITCODE
    if ($vfCode -eq 1 -and $vfFixed -eq 0 -and $vfAgain -eq 0 `
        -and $vfOut -like '*Order.g.cs: editado a mano*' -and $vfOut -like '*Old.g.cs: sobra*' `
        -and $vfOut -like '*Item.g.cs: no corresponde al modelo*' -and $vfOut -like '*model.g.ts: no corresponde a los servicios*' `
        -and -not (Test-Path (Join-Path $vf 'orders\src\Orders.Domain\Orders\Old.g.cs')) -and (Get-Content $orderG -Raw) -notlike '*a mano*' `
        -and (Get-Content (Join-Path $vf 'catalog\src\Catalog.Api\Features\Items\Item.g.cs') -Raw) -like '*Code*') {
        Pass 'verify: a .g.cs edited by hand, a model changed without regenerating, what is left over and the system out of date (code 1); --fix regenerates'
    } else { $vfOut | Out-String -Width 400 | Write-Host; $vfFix | Out-String -Width 400 | Write-Host; Fail 'stratum verify finds and fixes' }
    $model = Get-Content $catalogJson -Raw
    [IO.File]::WriteAllText($catalogJson, ($model -replace '"stratumVersion": "[^"]*"', '"stratumVersion": "0.1.0"'))
    $vfOut = Get-DotnetOutput $StratumDll verify --path (Join-Path $vf 'catalog')
    if ($LASTEXITCODE -eq 2 -and $vfOut -like '*generado con Stratum 0.1.0*') {
        Pass 'verify: a service of another Stratum version asks to verify it with that version (code 2: the git hooks let it pass, the CI fails)'
    } else { $vfOut | Out-String -Width 400 | Write-Host; Fail 'stratum verify with another version' }

    Step 'Teams: owners (CODEOWNERS) and the plan of the change (stratum diff)'
    $pd = Join-Path $Work 'plan'
    New-Item -ItemType Directory -Path $pd | Out-Null
    function Invoke-PlanGit {
        $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        try { $out = & git -C $pd -c user.email=smoke@stratum -c user.name=smoke -c init.defaultBranch=main -c core.autocrlf=false @args 2>&1 | ForEach-Object { "$_" } }
        finally { $ErrorActionPreference = $eap }
        return ($out -join "`n")
    }
    $pdOrders = Join-Path $pd 'orders'
    $pdCatalog = Join-Path $pd 'catalog'
    Invoke-Dotnet $StratumDll new Orders -o $pdOrders --architecture clean-ddd --package-source $Pkgs
    Invoke-Dotnet $StratumDll enum add OrderStatus --values 'Draft, Confirmed, Cancelled' --path $pdOrders
    Invoke-Dotnet $StratumDll add entity Order --path $pdOrders --props 'Number:string, Status:OrderStatus'
    Invoke-Dotnet $StratumDll entity operation add Order Confirm --path $pdOrders
    Invoke-Dotnet $StratumDll new Catalog -o $pdCatalog --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Product --path $pdCatalog --props 'Name:string, Price:decimal, Sku:string?'
    Invoke-Dotnet $StratumDll aspire --path $pd --name Shop
    $pdMigrations = Join-Path $pdOrders 'src\Orders.Infrastructure\Migrations'
    New-Item -ItemType Directory -Path $pdMigrations -Force | Out-Null
    Set-Content -Path (Join-Path $pdMigrations 'OrdersDbContextModelSnapshot.cs') -Value '// snapshot'
    $null = Invoke-PlanGit init -q
    $null = Invoke-PlanGit add -A
    $null = Invoke-PlanGit commit -qm base
    $null = Invoke-PlanGit checkout -qb feature
    $owSet = Get-DotnetOutput $StratumDll owners set '@acme/pedidos' 'ana@acme.com' --path $pdOrders
    Invoke-Dotnet $StratumDll owners set '@acme/plataforma' --system --path $pd
    Add-Content -Path (Join-Path $pd '.github\CODEOWNERS') -Value '/docs/ @acme/docs'
    Invoke-Dotnet $StratumDll owners set '@acme/pedidos' '@luis' --path $pdOrders
    $owBad = Get-DotnetOutput $StratumDll owners set 'no vale' --path $pdOrders
    $owList = Get-DotnetOutput $StratumDll owners --path $pd
    $codeOwners = @(Get-Content (Join-Path $pd '.github\CODEOWNERS'))
    $serviceOwners = @(Get-Content (Join-Path $pdOrders '.github\CODEOWNERS'))
    if ($owSet -like '*Responsables de Orders: @acme/pedidos ana@acme.com*' -and $owBad -like '*no es un responsable v*lido*' `
        -and $codeOwners -contains '* @acme/plataforma' -and $codeOwners -contains '/orders/ @acme/pedidos @luis' -and $codeOwners -contains '/docs/ @acme/docs' `
        -and @($codeOwners | Where-Object { $_ -like '*stratum: responsables*' }).Count -eq 1 -and $serviceOwners -contains '* @acme/pedidos @luis' `
        -and (Get-Content (Join-Path $pdOrders 'stratum.json') -Raw).Contains('"owners": [') -and (Get-Content (Join-Path $pd 'stratum.workspace.json') -Raw).Contains('"owners": [') `
        -and $owList -like '*Catalog (catalog): los del sistema*') {
        Pass "owners: each service's and the system's in .github/CODEOWNERS (Stratum's block; your lines stay), checked"
    } else { "$owSet`n$owList`n$($codeOwners -join "`n")" | Out-String -Width 400 | Write-Host; Fail 'stratum owners' }

    Invoke-Dotnet $StratumDll entity update Product --path $pdCatalog --props 'Name:string, Price:int, Stock:int'
    Invoke-Dotnet $StratumDll entity update Order --path $pdOrders --props 'Number:string, Status:OrderStatus, Notes:string?'
    Invoke-Dotnet $StratumDll entity operation add Order Cancel --params 'Reason:string' --path $pdOrders
    Invoke-Dotnet $StratumDll entity lifecycle Order --state Status --transition 'Confirm: Draft -> Confirmed' --transition 'Cancel: Draft, Confirmed -> Cancelled' --path $pdOrders
    $pdText = Get-DotnetOutput $StratumDll diff --base main --path $pd
    $pdMd = Get-DotnetOutput $StratumDll diff --base main --markdown --path $pd
    $null = Get-DotnetOutput $StratumDll diff --base main --fail-on-breaking --path $pd
    $pdFail = $LASTEXITCODE
    Set-Content -Path (Join-Path $pdMigrations '20261213000000_Notes.cs') -Value '// migration'
    $pdMig = Get-DotnetOutput $StratumDll diff --base main --path $pd
    $pdSvc = Get-DotnetOutput $StratumDll diff --base main --path $pdOrders
    if ($pdText -like '*cambia Product.Price:decimal * Price:int  (rompe la API)*' -and $pdText -like '*quita la propiedad Product.Sku  (rompe la API)*' `
        -and $pdText -like '*a*ade la propiedad Product.Stock:int  `[base de datos`]*' -and $pdText -like '*Order.Cancel(Reason:string)*' `
        -and $pdText -like '*ciclo de vida de Order: Status*' -and $pdText -like '*Orders: cambia la base de datos y el PR no trae migraci*' `
        -and $pdText -like '*revisan @acme/pedidos @luis*' -and $pdText -like '*Catalog (catalog)  * revisan @acme/plataforma*' -and $pdFail -eq 1 `
        -and $pdMd.StartsWith('<!-- stratum:plan -->') -and $pdMd.Contains('#### Orders (`orders`)') -and $pdMd -like '*rompe la API*' `
        -and $pdMig -notlike '*no trae migraci*' -and $pdMig -like '*trae una migraci*n de EF Core*' -and $pdSvc -like 'Orders (.)*' -and $pdSvc -notlike '*Catalog*') {
        Pass 'diff: the plan of the change against main (what breaks the API, the database without migration, who reviews; markdown for the PR)'
    } else { "$pdText`n$pdMig`n$pdSvc" | Out-String -Width 400 | Write-Host; Fail 'stratum diff' }

    $ci = Get-Content (Join-Path $pdOrders '.github\workflows\ci.yml') -Raw
    if ($ci.Contains('diff --base "$BASE" --markdown') -and $ci.Contains('pull-requests: write') -and $ci.Contains("if: github.event_name == 'pull_request'")) {
        Pass 'the CI comments the plan of the change on each pull request (stratum diff)'
    } else { Fail 'plan job in the CI' }

    Step 'Optimistic concurrency (row version, ETag, If-Match -> 412)'
    $cc = Join-Path $Work 'concurrency'
    Invoke-Dotnet $StratumDll new Shop -o (Join-Path $cc 'shop') --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Item --path (Join-Path $cc 'shop') --props 'Name:string' --db sqlserver
    Invoke-Dotnet $StratumDll new Sales -o (Join-Path $cc 'sales') --architecture clean-ddd --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Sale --path (Join-Path $cc 'sales') --props 'Number:string'
    $reserved = Get-DotnetOutput $StratumDll add entity Doc --path (Join-Path $cc 'shop') --props 'RowVersion:int'
    $shopItems = Join-Path $cc 'shop\src\Shop.Api\Features\Items'
    $sales = Join-Path $cc 'sales\src'
    function Read-Text([string]$path) { Get-Content $path -Raw }
    $null = Get-DotnetOutput $StratumDll verify --path (Join-Path $cc 'shop'); $shopOk = $LASTEXITCODE -eq 0
    $null = Get-DotnetOutput $StratumDll verify --path (Join-Path $cc 'sales'); $salesOk = $LASTEXITCODE -eq 0
    if ((Read-Text (Join-Path $shopItems 'Item.g.cs')) -like '*public byte`[`] RowVersion*' `
        -and (Read-Text (Join-Path $shopItems 'ItemConfiguration.g.cs')) -like '*RowVersion).IsRowVersion()*' `
        -and (Read-Text (Join-Path $sales 'Sales.Domain\Sales\Sale.g.cs')) -like '*public uint RowVersion { get; private set; }*' `
        -and (Read-Text (Join-Path $sales 'Sales.Infrastructure\Persistence\Sales\SaleConfiguration.g.cs')) -like '*RowVersion).IsRowVersion()*' `
        -and (Read-Text (Join-Path $shopItems 'ItemEndpoints.g.cs')) -like '*AddEndpointFilter(Concurrency.Filter)*' `
        -and (Read-Text (Join-Path $shopItems 'ItemEndpoints.g.cs')) -like '*ToDelete(db, id).ExecuteDeleteAsync*' `
        -and (Read-Text (Join-Path $sales 'Sales.Api\Features\Sales\SaleEndpoints.g.cs')) -like '*AddEndpointFilter(Concurrency.Filter)*' `
        -and (Read-Text (Join-Path $shopItems 'ItemContracts.g.cs')) -like '*: IRowVersioned*' `
        -and (Read-Text (Join-Path $sales 'Sales.Application\Sales\SaleQueries.g.cs')) -like '*RowVersion = entity.RowVersion.ToString*' `
        -and (Read-Text (Join-Path $cc 'shop\src\Shop.Api\Data\RowVersions.g.cs')) -like '*Convert.FromHexString*' `
        -and (Read-Text (Join-Path $sales 'Sales.Infrastructure\Persistence\RowVersions.g.cs')) -like '*uint.TryParse*' `
        -and (Read-Text (Join-Path $cc 'shop\tests\Shop.Api.Tests\ApiFactory.g.cs')) -like '*ReplaceService<IModelCustomizer, SqliteModelCustomizer>*' `
        -and $reserved -like '*RowVersion*' -and -not (Test-Path (Join-Path $cc 'shop\src\Shop.Api\Features\Docs')) `
        -and (Read-Text (Join-Path $bo 'src\stratum\http.g.ts')) -like '*"If-Match"*' -and (Read-Text (Join-Path $bo 'src\stratum\ui.g.tsx')) -like '*status === 412*' `
        -and $shopOk -and $salesOk) {
        Pass 'concurrency: row version (xmin / rowversion) in both architectures, ETag and If-Match in the endpoints (412), RowVersion reserved; the backoffice sends it'
    } else { $reserved | Out-String -Width 400 | Write-Host; Fail 'optimistic concurrency' }

    Step 'stratum studio'
    $studioPort = 5988
    $env:STRATUM_STUDIO_LANGUAGE = 'es'   # the checks below look for Spanish texts
    $env:STRATUM_HOME = Join-Path $work 'home'   # the designers' views, not in the user's ~/.stratum
    $savedAnthropicKey = $env:ANTHROPIC_API_KEY   # the assistant's checks start without a key
    $env:ANTHROPIC_API_KEY = $null
    $studio = Start-Process dotnet -ArgumentList $StratumDll, 'studio', '--path', $sys, '--port', $studioPort, '--no-browser' -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $Work 'studio.out.log') -RedirectStandardError (Join-Path $Work 'studio.err.log')
    $studioBase = "http://127.0.0.1:$studioPort"
    $studioUp = $false
    for ($i = 0; $i -lt 50 -and -not $studioUp; $i++) {
        try { $studioUp = ($Http.GetAsync("$studioBase/").GetAwaiter().GetResult().StatusCode -eq 'OK') } catch { Start-Sleep -Milliseconds 200 }
    }
    if (-not $studioUp) { Fail 'studio did not start' }
    $homeHtml = $Http.GetStringAsync("$studioBase/").GetAwaiter().GetResult()
    foreach ($s in 'Orders', 'Billing', 'Notifications') {
        if ($homeHtml -notlike "*>$s<*") { Fail "studio: $s missing on the system page" }
    }
    Pass 'studio lists the services of the system'
    if (-not $homeHtml.Contains('.app > .main {') -or $homeHtml -match '(?m)^\s*\.main \{') { Stop-Process -Id $studio.Id -Force; Fail 'studio: a bare .main rule (it hides the names in the editor suggestions)' }
    # Own client: the first render of a page (Razor compilation, file scans) can be slow on CI runners.
    $studioHttp = New-Object System.Net.Http.HttpClient
    $studioHttp.Timeout = [TimeSpan]::FromSeconds(60)
    foreach ($p in 'services', 'events', 'stories', 'changes', 'spec', 'run', 'access', 'web', 'system/files', 'system/databases', 'templates', 'service', 'entities', 'service/data', 'service/messaging', 'service/files', 'service/code', 'service/build', 'service/spec', 'service/remove', 'apply', '_framework/blazor.web.js', '_studio/monaco/vs/loader.js', '_studio/monaco/vs/editor/editor.main.js', '_studio/monaco/vs/editor/editor.main.css', '_studio/monaco/vs/basic-languages/csharp/csharp.js', '_studio/monaco/worker.js') {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        try { $code = [int]$studioHttp.GetAsync("$studioBase/$p").GetAwaiter().GetResult().StatusCode }
        catch { $code = "no response after $([int]$watch.Elapsed.TotalSeconds) s ($($_.Exception.InnerException.Message))" }
        if ($code -ne 200) { $studioHttp.Dispose(); Stop-Process -Id $studio.Id -Force; Fail "studio: /$p returned $code" }
        if ($watch.Elapsed.TotalSeconds -gt 10) { Write-Host "  (studio /$p took $([int]$watch.Elapsed.TotalSeconds) s)" -ForegroundColor Yellow }
    }
    $eventsHtml = $studioHttp.GetStringAsync("$studioBase/events").GetAwaiter().GetResult()
    $runHtml = $studioHttp.GetStringAsync("$studioBase/run?tab=gateway").GetAwaiter().GetResult()   # 0.84: Run in tabs; the gateway's, by link
    $runTabs = $studioHttp.GetStringAsync("$studioBase/run").GetAwaiter().GetResult()
    $servicesHtml = $studioHttp.GetStringAsync("$studioBase/services").GetAwaiter().GetResult()
    $eventsHtml = $studioHttp.GetStringAsync("$studioBase/events").GetAwaiter().GetResult()
    if ($runTabs.Contains('class="run-bar"') -and $runTabs.Contains('role="tablist"') -and $runTabs.Contains('id="tab-run"') -and -not $runTabs.Contains('id="tab-gateway"') -and $runHtml.Contains('id="tab-gateway"') -and $servicesHtml.Contains('id="tab-list"') -and $eventsHtml.Contains('table scroll-rows') -and $runTabs.Contains('id="nav-search"') -and $runTabs.Contains('class="group-toggle"')) { Pass 'studio: Run and Services in tabs (?tab= opens one), the event map scrolls, the menu searches and folds' } else { $studioHttp.Dispose(); Stop-Process -Id $studio.Id -Force; Fail 'studio: tabs, scrolling table or menu' }
    if ($runHtml.Contains('Servidor de cach') -and $runHtml.Contains('Valkey') -and $runHtml.Contains('arranca en un contenedor para')) { Pass "studio: the system's cache server (Redis, Valkey or Garnet) and who uses it" } else { $studioHttp.Dispose(); Stop-Process -Id $studio.Id -Force; Fail 'studio: cache server' }
    if ($runHtml -like '*Gateway (BFF)*' -and $runHtml -like '*/api/v1/orders*' -and $runHtml -like '*Shop.Gateway*') { Pass 'studio: gateway section (mode and routes)' } else { $studioHttp.Dispose(); Stop-Process -Id $studio.Id -Force; Fail 'studio: gateway section' }
    if ($runHtml.Contains('Sin migraciones:') -and $runHtml.Contains('Orders') -and $runHtml.Contains('Initial</span>, para que sus tablas')) { Pass 'studio: run warns about services without migrations (and creates their Initial first)' } else { $studioHttp.Dispose(); Stop-Process -Id $studio.Id -Force; Fail 'studio: no-migrations warning' }
    $codeWindow = $studioHttp.GetStringAsync("$studioBase/window/code").GetAwaiter().GetResult()
    if ($codeWindow.Contains('data-stratum-files') -and $codeWindow.Contains('data-fill="true"') -and $codeWindow.Contains('data-code-window="') -and $codeWindow.Contains('stratumCodeWindow') -and -not $codeWindow.Contains('class="sidebar"') -and $runHtml.Contains('Backoffice (React ') -and $runHtml.Contains('Shop.Backoffice')) { Pass 'studio: the code in a window of its own (no menu) and the backoffice in Run' } else { $studioHttp.Dispose(); Stop-Process -Id $studio.Id -Force; Fail 'studio: code window / backoffice in Run' }
    $studioHttp.Dispose()
    Pass 'studio pages render and blazor.web.js is served (interactive UI)'
    Pass 'studio serves the code editor (Monaco, embedded)'
    # IntelliSense (Roslyn, in the Studio) over a real service: what the editor has (not saved) plus a mistake on purpose.
    $codeFile = Join-Path $sys 'orders\src\Orders.Api\Program.cs'
    $codeText = (Get-Content $codeFile -Raw).TrimEnd() + "`nvar zzWhen = DateTime.Now.AddDays(missingThing);`n"
    $codeLine = ($codeText.TrimEnd() -split "`n").Count
    $codeHttp = New-Object System.Net.Http.HttpClient
    $codeHttp.Timeout = [TimeSpan]::FromSeconds(240)   # the first request loads the project (msbuild): seconds
    function Invoke-Code([string]$op, [int]$line, [int]$column) {
        $json = @{ file = $codeFile; text = $codeText; line = $line; column = $column } | ConvertTo-Json -Compress
        $content = New-Object System.Net.Http.StringContent($json, [Text.Encoding]::UTF8, 'application/json')
        $codeHttp.PostAsync("$studioBase/_studio/code/$op", $content).GetAwaiter().GetResult().Content.ReadAsStringAsync().GetAwaiter().GetResult()
    }
    $codeProblems = Invoke-Code 'problems' 1 1
    $codeComplete = Invoke-Code 'complete' $codeLine 27
    $codeHover = Invoke-Code 'hover' $codeLine 28
    $codeSignature = Invoke-Code 'signature' $codeLine 35
    # "builder." on a line of its own with a declaration below (it parses as a type): its members all the same.
    $codeText = $codeText + "builder.`nvar zzAfter = 1;`n"
    $codeNext = Invoke-Code 'complete' ($codeLine + 1) 9
    $codeHttp.Dispose()
    $codeErrors = ([regex]::Matches($codeProblems, '"error":true')).Count
    $codeAt = '"line":' + $codeLine + ',"column":35'
    if ($codeProblems.Contains('"ready":true') -and $codeProblems.Contains($codeAt) -and $codeProblems.Contains('"code":"CS0103"') `
        -and $codeComplete.Contains('"label":"AddDays"') -and $codeHover.Contains('DateTime.AddDays(double value)') -and $codeSignature.Contains('double value') -and $codeNext.Contains('"label":"Services"')) {
        Pass 'studio IntelliSense on a service: errors while typing, members after the dot, hover with the docs, signature help'
        if ($codeErrors -ne 1) { Write-Host "  (IntelliSense sees $codeErrors errors in Program.cs, 1 expected: $codeProblems)" -ForegroundColor Yellow }
    } else { Stop-Process -Id $studio.Id -Force; Fail "studio IntelliSense: $codeProblems | $codeHover | $codeSignature | $codeNext" }
    # The explorer of "Your code" (/_studio/files): the tree, file operations from templates, and their guards.
    $filesHttp = New-Object System.Net.Http.HttpClient
    $filesRoot = Join-Path $sys 'orders'
    function Invoke-Files([string]$op, $body, [string]$origin) {
        $request = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Post, "$studioBase/_studio/files/$op")
        $request.Content = New-Object System.Net.Http.StringContent(($body | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
        if ($origin) { $null = $request.Headers.TryAddWithoutValidation('Origin', $origin) }
        $response = $filesHttp.SendAsync($request).GetAwaiter().GetResult()
        if ($origin) { return [string][int]$response.StatusCode }
        $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    }
    $filesTree = $filesHttp.GetStringAsync("$studioBase/_studio/files/tree?root=$([uri]::EscapeDataString($filesRoot))").GetAwaiter().GetResult()
    $filesScript = $filesHttp.GetStringAsync("$studioBase/_studio/files.js").GetAwaiter().GetResult()
    $fx = 'src/Orders.Api/Features/Explorer'
    $fNew = Invoke-Files 'create' @{ root = $filesRoot; path = "$fx/PriceRules.cs"; template = 'Record' }
    $fDup = Invoke-Files 'duplicate' @{ root = $filesRoot; path = "$fx/PriceRules.cs" }
    $fRen = Invoke-Files 'rename' @{ root = $filesRoot; path = "$fx/PriceRulesCopy.cs"; newPath = "$fx/Sub/Discounts.cs" }
    $gGen = Invoke-Files 'delete' @{ root = $filesRoot; path = 'src/Orders.Api/StratumWiring.g.cs' }
    $gModel = Invoke-Files 'rename' @{ root = $filesRoot; path = 'stratum.json'; newPath = 'x.json' }
    $gOut = Invoke-Files 'delete' @{ root = $filesRoot; path = '../billing/stratum.json' }
    $gOrigin = Invoke-Files 'delete' @{ root = $filesRoot; path = $fx } 'http://evil.example'
    $fDel = Invoke-Files 'delete' @{ root = $filesRoot; path = $fx }
    $filesHttp.Dispose()
    if ($filesScript.Contains('window.stratumFiles') -and $filesTree.Contains('"path":"stratum.json"') -and $filesTree.Contains('"kind":"generated"') -and $filesTree.Contains('"pair":"') `
        -and $fNew.Contains('namespace Orders.Api.Features.Explorer;') -and $fNew.Contains('public sealed record PriceRules();') -and $fDup.Contains('PriceRulesCopy.cs') -and $fRen.Contains('Sub/Discounts.cs') `
        -and $gGen.Contains('es de Stratum') -and $gModel.Contains('es el modelo del servicio') -and $gOut.Contains('fuera de la carpeta') -and $gOrigin -eq '403' `
        -and (Test-Path (Join-Path $filesRoot 'src\Orders.Api\StratumWiring.g.cs')) -and -not (Test-Path (Join-Path $filesRoot 'src\Orders.Api\Features\Explorer'))) {
        Pass "studio explorer: tree, new file from a template, duplicate, move, delete; Stratum's files, the model, outside the folder and other sites refused"
    } else { Stop-Process -Id $studio.Id -Force; Fail "studio explorer: $($filesTree.Substring(0, [Math]::Min(300, $filesTree.Length))) | $fNew | $fDup | $fRen | $gGen | $gModel | $gOut | $gOrigin | $fDel" }
    # The assistant (side panel, Claude): without a key it asks for one; the key is kept encrypted; other sites are refused.
    $asHttp = New-Object System.Net.Http.HttpClient
    function Invoke-Assistant([string]$op, [string]$json, [string]$origin) {
        $request = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Post, "$studioBase/_studio/assistant/$op")
        $request.Content = New-Object System.Net.Http.StringContent($json, [Text.Encoding]::UTF8, 'application/json')
        if ($origin) { $null = $request.Headers.TryAddWithoutValidation('Origin', $origin) }
        $response = $asHttp.SendAsync($request).GetAwaiter().GetResult()
        return @{ Code = [int]$response.StatusCode; Body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() }
    }
    $asStatus = $asHttp.GetStringAsync("$studioBase/_studio/assistant/status").GetAwaiter().GetResult()
    $asNoKey = (Invoke-Assistant 'chat' '{"conversation":"smoke","message":"hola"}' $null).Body
    $null = Invoke-Assistant 'settings' '{"apiKey":"test-key","model":"claude-sonnet-5-5"}' $null
    $asSaved = $asHttp.GetStringAsync("$studioBase/_studio/assistant/status").GetAwaiter().GetResult()
    $asForeign = (Invoke-Assistant 'chat' '{"conversation":"x","message":"hola"}' 'http://evil.example').Code
    $asHttp.Dispose()
    $asFile = Get-Content (Join-Path $work 'home\assistant.json') -Raw
    if ($asStatus.Contains('"configured":false') -and $asNoKey.Contains('"settings":true') -and $asSaved.Contains('"keySource":"saved"') `
        -and -not $asFile.Contains('test-key') -and $asForeign -eq 403) {
        Pass 'studio assistant: asks for the key, keeps it encrypted, refuses other sites'
    } else { Stop-Process -Id $studio.Id -Force; Fail "studio assistant: $asStatus | $asNoKey | $asSaved | $asForeign" }
    # The assistant with GitHub Copilot: the setting (only claude or copilot) and what the Copilot CLI says, whether it's installed or not.
    $cpHttp = New-Object System.Net.Http.HttpClient
    $cpHttp.Timeout = [TimeSpan]::FromSeconds(90)
    function Send-CopilotSetting([string]$json) {
        $content = New-Object System.Net.Http.StringContent($json, [Text.Encoding]::UTF8, 'application/json')
        [int]$cpHttp.PostAsync("$studioBase/_studio/assistant/settings", $content).GetAwaiter().GetResult().StatusCode
    }
    $cpBad = Send-CopilotSetting '{"provider":"gemini"}'
    $null = Send-CopilotSetting '{"provider":"copilot","model":"auto"}'
    $cpStatus = $cpHttp.GetStringAsync("$studioBase/_studio/assistant/status").GetAwaiter().GetResult()
    $cpInfo = $cpHttp.GetStringAsync("$studioBase/_studio/assistant/copilot").GetAwaiter().GetResult()
    $null = Send-CopilotSetting '{"provider":"claude"}'
    $cpBack = $cpHttp.GetStringAsync("$studioBase/_studio/assistant/status").GetAwaiter().GetResult()
    $cpHttp.Dispose()
    if ($cpBad -eq 400 -and $cpStatus.Contains('"provider":"copilot"') -and $cpStatus.Contains('"model":"auto"') -and $cpInfo.Contains('"available":') -and $cpBack.Contains('"provider":"claude"')) {
        Pass 'studio assistant with Copilot: the setting and the Copilot CLI status'
    } else { Stop-Process -Id $studio.Id -Force; Fail "studio assistant with Copilot: $cpBad | $cpStatus | $cpInfo | $cpBack" }
    if (([regex]::Matches($eventsHtml, 'class="ev-mini')).Count -ge 3 -and $eventsHtml -like '*orders.order-created*' -and $eventsHtml -like '*href="/designer"*') { Pass 'studio event map: compact summary of services and events, link to the designer' }
    else { Stop-Process -Id $studio.Id -Force; Fail 'studio: event map' }

    $entHttp = New-Object System.Net.Http.HttpClient
    $entHttp.Timeout = [TimeSpan]::FromSeconds(60)
    $ent = $entHttp.GetStringAsync("$studioBase/entities?open=orders&dialog=property:Total").GetAwaiter().GetResult()
    $enumDialog = $entHttp.GetStringAsync("$studioBase/entities?open=orders&dialog=enum").GetAwaiter().GetResult()
    $entHttp.Dispose()
    if ($ent -like '*class="modal-backdrop"*' -and $ent -like '*Propiedad Total*' -and $ent -like '*Guardar y cerrar*' -and $enumDialog -like '*Nuevo enumerado*') { Pass 'studio entity dialogs: property and enumeration open in floating windows' }
    else { Stop-Process -Id $studio.Id -Force; Fail 'studio: entity dialogs' }
    $wkHttp = New-Object System.Net.Http.HttpClient
    $wkHttp.Timeout = [TimeSpan]::FromSeconds(60)
    $workerEntities = $wkHttp.GetStringAsync("$studioBase/entities?open=mailer").GetAwaiter().GetResult()
    $workerGeneral = $wkHttp.GetStringAsync("$studioBase/service?open=mailer").GetAwaiter().GetResult()
    $servicesHtml = $wkHttp.GetStringAsync("$studioBase/services").GetAwaiter().GetResult()
    $wkHttp.Dispose()
    if ($workerEntities.Contains('es un worker') -and $workerGeneral.Contains('Tareas programadas') -and $workerGeneral.Contains('value="SendDigest"') `
        -and -not $workerGeneral.Contains('OpenAPI + Scalar') -and $servicesHtml.Contains('>Worker<')) {
        Pass 'studio: the worker (no entities, its scheduled jobs, no API features)'
    } else { Stop-Process -Id $studio.Id -Force; Fail 'studio: worker' }

    # Events designer: its page, its model, and the batch API (preview writes nothing; save is all or nothing).
    $designer = "$studioBase/designer"
    $designerHttp = New-Object System.Net.Http.HttpClient
    $designerHttp.Timeout = [TimeSpan]::FromSeconds(60)
    function Invoke-Designer([string]$action, [string]$json) {
        $content = New-Object System.Net.Http.StringContent($json, [Text.Encoding]::UTF8, 'application/json')
        $designerHttp.PostAsync("$designer/api/$action", $content).GetAwaiter().GetResult().Content.ReadAsStringAsync().GetAwaiter().GetResult()
    }
    $page = $designerHttp.GetStringAsync($designer).GetAwaiter().GetResult()
    $model = $designerHttp.GetStringAsync("$designer/api/model").GetAwaiter().GetResult()
    if ($page -like '*ador de eventos*' -and $model -like '*"name":"Billing"*') { Pass 'events designer: page and model' }
    else { Stop-Process -Id $studio.Id -Force; Fail 'designer page/model' }
    $billingJson = Join-Path $sys 'billing\stratum.json'
    $ordersJson = Join-Path $sys 'orders\stratum.json'
    $connect = '{"changes":[{"kind":"connect","publisher":"Billing","entity":"Invoice","event":"Created","consumer":"Orders"}],"layout":{"orders":{"x":40,"y":40},"billing":{"x":480,"y":40}}}'
    $before = Get-Content $billingJson -Raw
    $preview = Invoke-Designer 'preview' $connect
    if ($preview -like '*"saved":false*' -and $preview -like '*activada en Billing*' -and (Get-Content $billingJson -Raw) -eq $before) { Pass 'designer preview: plan for both services, nothing written' }
    else { Stop-Process -Id $studio.Id -Force; Fail "designer preview: $preview" }
    $saved = Invoke-Designer 'save' $connect
    $billingEvents = Get-Content (Join-Path $sys 'billing\src\Billing.Application\IntegrationEvents\InvoiceIntegrationEvents.g.cs') -Raw
    if ($saved -like '*"saved":true*' -and (Get-Content $billingJson -Raw) -like '*"publishedEvents"*' -and $billingEvents -like '*record InvoiceCreated*' -and $billingEvents -notlike '*record InvoiceUpdated*' -and (Get-Content $ordersJson -Raw) -like '*"service": "Billing"*' -and (Test-Path (Join-Path $sys 'stratum.designer.json'))) {
        Pass 'designer save: publishes only Invoice.Created, Orders subscribes, layout kept'
    } else { Stop-Process -Id $studio.Id -Force; Fail "designer save: $saved" }
    $bad = Invoke-Designer 'save' '{"changes":[{"kind":"disconnect","publisher":"Billing","entity":"Invoice","event":"Created","consumer":"Orders"},{"kind":"connect","publisher":"Orders","entity":"Order","event":"Created","consumer":"Orders"}]}'
    if ($bad -like '*"saved":false*' -and (Get-Content $ordersJson -Raw) -like '*"service": "Billing"*') { Pass 'designer: a batch with an error writes nothing' }
    else { Stop-Process -Id $studio.Id -Force; Fail "designer error batch: $bad" }
    Invoke-Designer 'save' '{"changes":[{"kind":"disconnect","publisher":"Billing","entity":"Invoice","event":"Created","consumer":"Orders"}]}' | Out-Null
    if ((Get-Content $ordersJson -Raw) -notlike '*"service": "Billing"*') { Pass 'designer: disconnect removes the subscription' }
    else { Stop-Process -Id $studio.Id -Force; Fail 'designer disconnect' }
    Invoke-Designer 'save' '{"changes":[],"layout":{}}' | Out-Null
    if ($designerHttp.GetStringAsync("$designer/api/model").GetAwaiter().GetResult() -like '*"layout":{}*') { Pass 'designer: a canvas left empty stays empty' }
    else { Stop-Process -Id $studio.Id -Force; Fail 'designer empty canvas' }
    # Entity designer of a service: a new entity and an optional relation to it (set null), saved in one batch.
    $entityDesigner = "$studioBase/entity-designer"
    $relate = '{"service":"orders","changes":[{"kind":"entity","entity":"Customer","properties":"Name:string"},{"kind":"relation","entity":"Order","property":"CustomerId","target":"Customer","optional":true,"onDelete":"setNull"}],"layout":{"Customer":{"x":40,"y":300}}}'
    function Invoke-EntityDesigner([string]$action, [string]$json) {
        $content = New-Object System.Net.Http.StringContent($json, [Text.Encoding]::UTF8, 'application/json')
        $designerHttp.PostAsync("$entityDesigner/api/$action", $content).GetAwaiter().GetResult().Content.ReadAsStringAsync().GetAwaiter().GetResult()
    }
    $edPage = $designerHttp.GetStringAsync("$entityDesigner`?service=orders").GetAwaiter().GetResult()
    $edModel = $designerHttp.GetStringAsync("$entityDesigner/api/model?service=orders").GetAwaiter().GetResult()
    $edPreview = Invoke-EntityDesigner 'preview' $relate
    $edSaved = Invoke-EntityDesigner 'save' $relate
    $orderConfig = Get-Content (Join-Path $sys 'orders\src\Orders.Api\Features\Orders\OrderConfiguration.g.cs') -Raw
    if ($edPage -like '*ador de entidades*' -and $edModel -like '*"name":"Order"*' -and $edPreview -like '*"saved":false*' -and $edSaved -like '*"saved":true*' `
        -and $edSaved -like '*"needsMigration":true*' -and $orderConfig -like '*OnDelete(DeleteBehavior.SetNull)*') {
        Pass 'entity designer: page, model, preview and save (new entity + optional relation, set null)'
    } else { Stop-Process -Id $studio.Id -Force; Fail "entity designer: $edSaved" }
    # Positions and view are saved as they change (no "Save"): the positions in the system, the view per person.
    $content = New-Object System.Net.Http.StringContent('{"layout":{"orders":{"x":321,"y":45}},"view":{"x":-120,"y":30,"z":0.75}}', [Text.Encoding]::UTF8, 'application/json')
    $null = $designerHttp.PostAsync("$studioBase/designer/api/layout", $content).GetAwaiter().GetResult()
    $null = Invoke-EntityDesigner 'layout' '{"service":"orders","layout":{"Order":{"x":640,"y":80}},"view":{"x":15,"y":-60,"z":1.5}}'
    $dModel = $designerHttp.GetStringAsync("$studioBase/designer/api/model").GetAwaiter().GetResult()
    $edModel = $designerHttp.GetStringAsync("$entityDesigner/api/model?service=orders").GetAwaiter().GetResult()
    if ($dModel.Contains('"orders":{"x":321,"y":45}') -and $dModel.Contains('"view":{"x":-120,"y":30,"z":0.75}') `
        -and $edModel.Contains('"Order":{"x":640,"y":80}') -and $edModel.Contains('"view":{"x":15,"y":-60,"z":1.5}') `
        -and (Test-Path (Join-Path $work 'home\designer-views.json'))) {
        Pass 'designers: positions (system) and pan/zoom (per person) saved as they change, restored on open'
    } else { Stop-Process -Id $studio.Id -Force; Fail "designers layout/view: $dModel" }
    # Event traces: the window and its report (the services aren't running here, so they show as offline).
    $tracesPage = $designerHttp.GetStringAsync("$studioBase/traces").GetAwaiter().GetResult()
    $traces = $designerHttp.GetStringAsync("$studioBase/traces/api/report?minutes=15").GetAwaiter().GetResult()
    if ($tracesPage -like '*Trazas de eventos*' -and $traces -like '*"name":"Orders"*' -and $traces -like '*"state":"offline"*' -and $traces -like '*"events":`[`]*') {
        Pass 'event traces: window and report (services not running: offline, no events)'
    } else { Stop-Process -Id $studio.Id -Force; Fail "event traces: $traces" }
    # Scenarios in the Studio: the list, the schema built from the system, the page and its script, "Save as a scenario" in the traces.
    $scStudioList = $designerHttp.GetStringAsync("$studioBase/_studio/scenarios/list").GetAwaiter().GetResult()
    $scStudioSchema = $designerHttp.GetStringAsync("$studioBase/_studio/scenarios/schema").GetAwaiter().GetResult()
    $scStudioPage = $designerHttp.GetStringAsync("$studioBase/system/scenarios").GetAwaiter().GetResult()
    $scStudioJs = $designerHttp.GetStringAsync("$studioBase/_studio/scenarios.js").GetAwaiter().GetResult()
    if ($scStudioList -like '*"scenariosClient":true*' -and $scStudioSchema -like '*"orders.order-created"*' -and $scStudioSchema -like '*"defaultSnippets"*' `
        -and $scStudioPage -like '*data-stratum-scenarios*' -and $scStudioJs -like '*window.stratumScenarios*' -and $tracesPage -like '*id="as-scenario"*') {
        Pass 'studio scenarios: list, schema of the system (topics, services, users), page and "Save as a scenario" in the traces'
    } else { Stop-Process -Id $studio.Id -Force; Fail "studio scenarios: $scStudioList" }
    $designerHttp.Dispose()
    Stop-Process -Id $studio.Id -Force

    # The same Studio in English.
    $env:STRATUM_STUDIO_LANGUAGE = 'en'
    $studio = Start-Process dotnet -ArgumentList $StratumDll, 'studio', '--path', $sys, '--port', $studioPort, '--no-browser' -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $Work 'studio-en.out.log') -RedirectStandardError (Join-Path $Work 'studio-en.err.log')
    $enHttp = New-Object System.Net.Http.HttpClient
    $enHttp.Timeout = [TimeSpan]::FromSeconds(60)
    $enHome = $null
    for ($i = 0; $i -lt 100 -and -not $enHome; $i++) {
        try { $enHome = $enHttp.GetStringAsync("$studioBase/").GetAwaiter().GetResult() } catch { Start-Sleep -Milliseconds 300 }
    }
    $enDialog = $enHttp.GetStringAsync("$studioBase/entities?open=orders&dialog=enum").GetAwaiter().GetResult()
    $enDesigner = $enHttp.GetStringAsync("$studioBase/designer").GetAwaiter().GetResult()
    $enHttp.Dispose()
    # 0.93: stratum ps shows the Studio, and not once it is killed.
    $psOn = Get-DotnetOutput $StratumDll ps
    Stop-Process -Id $studio.Id -Force
    $studio.WaitForExit()
    $psOff = Get-DotnetOutput $StratumDll ps
    if ($psOn -like "*Studio (http://localhost:$studioPort)*" -and $psOff -like '*nada en marcha*') { Pass 'stratum ps: what is running, and nothing after closing the Studio' } else { Fail "stratum ps: $psOn | $psOff" }
    Remove-Item Env:STRATUM_STUDIO_LANGUAGE
    Remove-Item Env:STRATUM_HOME -ErrorAction SilentlyContinue
    $env:ANTHROPIC_API_KEY = $savedAnthropicKey
    if ($enHome -like '*System overview*' -and $enHome -like '*lang="en"*' -and $enDialog -like '*New enumeration*' -and $enDialog -like '*Add value*' -and $enDesigner -like '*Event designer*') {
        Pass 'studio in English (pages, dialogs and the events designer)'
    } else { Fail 'studio: English' }

    # The Studio used with the mouse, in a real browser (scripts\studio-clicks.mjs). In CI it can't be skipped.
    $clicksSkipped = $null
    $npm = Get-Command npm.cmd -ErrorAction SilentlyContinue
    if (-not $npm) { $npm = Get-Command npm -ErrorAction SilentlyContinue }
    if (-not $npm -or -not (Get-Command node -ErrorAction SilentlyContinue)) { $clicksSkipped = 'it needs Node.js 22+' }
    else {
        $ck = Join-Path $Work 'clicks'
        New-Item -ItemType Directory -Path $ck -Force | Out-Null
        $eap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        Push-Location $ck
        try {
            & $npm.Source init -y *> $null
            $npmOut = & $npm.Source install --no-audit --no-fund playwright-core@1 2>&1 | ForEach-Object { "$_" }
            $npmCode = $LASTEXITCODE
        } finally { Pop-Location; $ErrorActionPreference = $eap }
        if ($npmCode -ne 0) { $npmOut | Select-Object -Last 20 | Out-String -Width 400 | Write-Host; Fail 'npm install playwright-core' }
        Copy-Item (Join-Path $PSScriptRoot 'studio-clicks.mjs') $ck
        Copy-Item (Join-Path $PSScriptRoot 'legacy-system') $ck -Recurse   # the system that a step reads
        $ckVariables = @{ STRATUM = $StratumDll; PACKAGES = $Pkgs; ASCII = '1'; BROWSER = $env:E2E_BROWSER }
        $ckSaved = @{}
        foreach ($name in $ckVariables.Keys) { $ckSaved[$name] = [Environment]::GetEnvironmentVariable($name); [Environment]::SetEnvironmentVariable($name, $ckVariables[$name]) }
        $ErrorActionPreference = 'Continue'
        try {
            & node (Join-Path $ck 'studio-clicks.mjs') 2>&1 | ForEach-Object { Write-Host "$_" }
            $ckCode = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $eap
            foreach ($name in $ckSaved.Keys) { [Environment]::SetEnvironmentVariable($name, $ckSaved[$name]) }
        }
        if ($ckCode -eq 0) { Pass 'studio with clicks: pages, design forms, change mode, code editor, and closing it leaves nothing running' }
        elseif ($ckCode -eq 3) { $clicksSkipped = 'no Chrome, Edge or Chromium; $env:E2E_BROWSER = the executable' }
        else { Fail "studio with clicks (screenshots in $(Join-Path ([IO.Path]::GetTempPath()) 'stratum-studio-clicks'))" }
    }
    if ($clicksSkipped) {
        if ($env:CI) { Fail "studio with clicks: $clicksSkipped" }
        Write-Host "  - studio with clicks: skipped ($clicksSkipped)" -ForegroundColor Yellow
    }

    Step 'stratum import openapi'
    $librarySpec = @'
openapi: 3.0.3
info:
  title: Library API
  version: 1.0.0
paths:
  /authors:
    get:
      responses:
        '200':
          description: All
          content:
            application/json:
              schema:
                type: array
                items:
                  $ref: '#/components/schemas/Author'
    post:
      requestBody:
        content:
          application/json:
            schema:
              $ref: '#/components/schemas/Author'
      responses:
        '201':
          description: Created
  /authors/{id}:
    get:
      responses:
        '200':
          description: One
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/Author'
  /books:
    post:
      requestBody:
        content:
          application/json:
            schema:
              $ref: '#/components/schemas/Book'
      responses:
        '201':
          description: Created
  /books/{id}/lend:
    post:
      requestBody:
        content:
          application/json:
            schema:
              type: object
              required: [member]
              properties:
                member:
                  type: string
      responses:
        '204':
          description: Lent
  /stats:
    get:
      responses:
        '200':
          description: Stats
components:
  schemas:
    Author:
      type: object
      required: [full_name]
      properties:
        id:
          type: string
          format: uuid
        full_name:
          type: string
        born:
          type: string
          format: date
    Book:
      type: object
      required: [title, author_id]
      properties:
        title:
          type: string
        author_id:
          type: string
          format: uuid
        pages:
          type: integer
        tags:
          type: array
          items:
            type: string
'@
    Set-Content -Path (Join-Path $Work 'library.yaml') -Value $librarySpec -Encoding UTF8
    $out = Get-DotnetOutput $StratumDll import openapi (Join-Path $Work 'library.yaml') -a clean-ddd -o (Join-Path $Work 'imported') --package-source $Pkgs
    if ($out -like '*Author (/api/v1/authors): FullName:string, Born:date?*' -and $out -like '*Book (/api/v1/books): Title:string, AuthorId:Author, Pages:int?*' -and $out -like '*Lend(Member:string)*BookLent*' -and $out -like '*Pages:int?, Tags:string`[`]*' -and $out -like '*GET /stats*' -and (Test-Path (Join-Path $Work 'imported\src\LibraryAPI.Domain\Books\Book.Lend.cs'))) {
        Pass 'import openapi: entities, references, operations and a report of the rest'
    } else { $out | Out-String -Width 400 | Write-Host; Fail 'import openapi' }
    # Lifecycle of an aggregate (clean-ddd): the state, its transitions per operation and their checks (built and tested below).
    $imp = Join-Path $Work 'imported'
    $ibd = Join-Path $imp 'src\LibraryAPI.Domain\Books'
    Invoke-Dotnet $StratumDll enum add BookState --values 'OnShelf, Lent, Lost' --path $imp
    Invoke-Dotnet $StratumDll entity update Book --props 'Title:string, AuthorId:Author, Pages:int?, Tags:string[], State:BookState' --path $imp
    Invoke-Dotnet $StratumDll entity operation add Book Return --path $imp
    $lcBad = Get-DotnetOutput $StratumDll entity lifecycle Book --state State --transition 'Lend: OnShelf -> Gone' --path $imp
    $lcOut = Get-DotnetOutput $StratumDll entity lifecycle Book --state State --transition 'Lend: OnShelf -> Lent' --transition 'Return: Lent -> OnShelf' --path $imp
    Invoke-Dotnet $StratumDll spec --path $imp
    $lcOps = Get-Content (Join-Path $ibd 'BookOperations.g.cs') -Raw
    $lcEntity = Get-Content (Join-Path $ibd 'Book.g.cs') -Raw
    $lcHandler = Get-Content (Join-Path $imp 'src\LibraryAPI.Application\Books\BookOperations.g.cs') -Raw
    $lcSpec = Get-Content (Join-Path $imp 'docs\especificacion.g.md') -Raw
    $null = Get-DotnetOutput $StratumDll verify --path $imp
    $lcVerified = $LASTEXITCODE -eq 0
    if ($lcOut -like '*OnShelf (inicial): Lend * Lent*' -and $lcOut -like '*Lost: final*' -and $lcBad -like "*'Gone' no es un valor de BookState*" `
        -and $lcOps.Contains('public bool CanLend => State is BookState.OnShelf;') -and $lcOps.Contains('throw new DomainException($"Return needs State Lent (it is {State}).");') `
        -and $lcHandler.Contains('entity.PerformLend(command.Member);') -and $lcEntity.Contains('if (state != BookState.OnShelf)') `
        -and $lcSpec.Contains('OnShelf --> Lent: Lend') -and $lcVerified) {
        Pass 'entity lifecycle: states and transitions with their checks, the diagram and the specification'
    } else { "$lcOut`n$lcBad" | Out-String -Width 400 | Write-Host; Fail 'entity lifecycle' }

    # Change history (stratum entity audit): Shipment (vertical, with lists and enums) and Book (clean-ddd), built and tested below.
    $auFull = Join-Path $Work 'full'
    $auOut = Get-DotnetOutput $StratumDll entity audit Shipment --path $auFull
    Invoke-Dotnet $StratumDll entity audit Book --path $imp
    $fd = Join-Path $auFull 'src\Orders.Api'
    $auAudit = Get-Content (Join-Path $fd 'Data\Audit.g.cs') -Raw
    $auShip = Get-Content (Join-Path $fd 'Features\Shipments\ShipmentEndpoints.g.cs') -Raw
    $auBook = Get-Content (Join-Path $imp 'src\LibraryAPI.Api\Features\Books\BookEndpoints.g.cs') -Raw
    $auInfra = Get-Content (Join-Path $imp 'src\LibraryAPI.Infrastructure\InfrastructureExtensions.g.cs') -Raw
    $null = Get-DotnetOutput $StratumDll verify --path $auFull
    $auVerified = $LASTEXITCODE -eq 0
    $null = Get-DotnetOutput $StratumDll verify --path $imp
    $auVerified = $auVerified -and $LASTEXITCODE -eq 0
    if ($auOut -like '*GET /api/v1/shipments/{id}/history*' -and $auAudit.Contains('Audited = new(StringComparer.Ordinal) { "Shipment" }') `
        -and $auAudit.Contains('builder.ToTable("audit_entries")') -and (Get-Content (Join-Path $fd 'Data\RowVersions.g.cs') -Raw).Contains('optionsBuilder.AddInterceptors(AuditInterceptor.Instance);') `
        -and (Get-Content (Join-Path $fd 'StratumWiring.g.cs') -Raw).Contains('builder.Services.AddHttpContextAccessor();') `
        -and $auShip.Contains('WithName("GetShipmentHistory")') -and $auShip.Contains('db.Add(AuditEntry.Deleted("Shipment", id));') `
        -and -not (Get-Content (Join-Path $fd 'Features\Products\ProductEndpoints.g.cs') -Raw).Contains('History') `
        -and (Test-Path (Join-Path $imp 'src\LibraryAPI.Application\Auditing\AuditTrail.g.cs')) -and $auInfra.Contains('AddScoped<global::LibraryAPI.Application.Auditing.IAuditTrail, AuditTrail>') `
        -and $auBook.Contains('trail.ReadAsync("Book", id, cancellationToken)') -and $auVerified) {
        Pass 'entity audit: history of each change (who, when, each field before and after), GET .../{id}/history, vertical and clean-ddd'
    } else { $auOut | Out-String -Width 400 | Write-Host; Fail 'entity audit' }

    Step 'stratum upgrade: services from before 0.22 (Msg.*, msg.json)'
    $old = Join-Path $Work 'oldnames'
    Invoke-Dotnet $StratumDll new Shipping -o $old --package-source $Pkgs
    Invoke-Dotnet $StratumDll add entity Parcel --path $old --props 'Code:string'
    Invoke-Dotnet $StratumDll messaging on --broker inMemory --path $old
    Invoke-Dotnet $StratumDll events on Parcel --path $old
    Get-ChildItem $old -Recurse -File | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } | ForEach-Object {
        $text = [IO.File]::ReadAllText($_.FullName)
        $new = [regex]::Replace($text, '\bStratum(?:Kit)?\.(?=(ServiceDefaults|Ddd|Messaging)\b)', 'Msg.')
        $new = [regex]::Replace($new, '\b(Add|Use|Map)Stratum(?=[A-Z])', '${1}Msg')
        $new = $new.Replace('StratumWiring', 'MsgWiring').Replace('"stratumVersion"', '"msgVersion"').Replace('pattern="StratumKit.*"', 'pattern="Msg.*"')
        if ($new -ne $text) { [IO.File]::WriteAllText($_.FullName, $new) }
    }
    Rename-Item (Join-Path $old 'stratum.json') 'msg.json'
    Rename-Item (Join-Path $old 'src\Shipping.Api\StratumWiring.g.cs') 'MsgWiring.g.cs'
    $blocked = Get-DotnetOutput $StratumDll add entity Box --path $old --props 'Size:int'
    $plan = Get-DotnetOutput $StratumDll upgrade --path $old --dry-run
    Invoke-Dotnet $StratumDll upgrade --path $old
    $leftovers = Get-ChildItem $old -Recurse -File -Include *.cs, *.csproj, *.props | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
        Select-String -Pattern '\bMsg\.(ServiceDefaults|Ddd|Messaging)|AddMsg|UseMsg'
    if ($blocked -like '*stratum upgrade*' -and $plan -like '*stratum.json*' -and (Test-Path (Join-Path $old 'stratum.json')) -and -not (Test-Path (Join-Path $old 'msg.json')) `
        -and (Test-Path (Join-Path $old 'src\Shipping.Api\StratumWiring.g.cs')) -and -not (Test-Path (Join-Path $old 'src\Shipping.Api\MsgWiring.g.cs')) `
        -and (Get-Content (Join-Path $old 'src\Shipping.Api\Program.cs') -Raw) -like '*AddStratumWiring()*' -and -not $leftovers `
        -and (Get-Content (Join-Path $old 'Directory.Packages.props') -Raw) -like '*Include="StratumKit.ServiceDefaults"*') {
        Pass 'upgrade migrates Msg.* / msg.json / MsgWiring to Stratum (user code included)'
    } else { $leftovers | Out-String -Width 400 | Write-Host; Fail 'legacy names migration' }

    Step 'Full services'
    foreach ($s in 'full', 'auth', 'regen', 'clean', 'features', 'imported', 'oldnames', 'team\services\orders', 'system\mailer') {
        Invoke-Dotnet build (Join-Path $Work $s) -c Release -v q -nologo;           Pass "$s builds"
        Invoke-Dotnet test  (Join-Path $Work $s) -c Release --no-build -v q -nologo; Pass "$s tests pass"
    }
    Invoke-Dotnet build (Join-Path $sys 'Shop.AppHost') -c Release -v q -nologo; Pass 'Aspire AppHost builds (deploys to Azure)'
    # 1.0: what stratum eject left is an ordinary system: it builds and its tests pass without a package of Stratum.
    foreach ($s in 'sales', 'notices') {
        Invoke-Dotnet build (Join-Path $ejOut $s) -c Release -v q -nologo;           Pass "ejected: $s builds"
        Invoke-Dotnet test  (Join-Path $ejOut $s) -c Release --no-build -v q -nologo; Pass "ejected: $s tests pass"
    }
    foreach ($s in 'orders', 'shipping') {
        Invoke-Dotnet build (Join-Path $shopOut $s) -c Release -v q -nologo
        Invoke-Dotnet test  (Join-Path $shopOut $s) -c Release --no-build -v q -nologo; Pass "example: $s builds and its tests pass"
    }
    foreach ($p in @(Get-ChildItem $ejOut -Directory | Where-Object { $_.Name -like '*.AppHost' -or $_.Name -like '*.Gateway' })) {
        Invoke-Dotnet build $p.FullName -c Release -v q -nologo; Pass "ejected: $($p.Name) builds"
    }
    Invoke-Dotnet $StratumDll monolith on --path $sys
    Invoke-Dotnet build (Join-Path $sys 'Shop.AppHost') -c Release -v q -nologo; Pass 'Aspire AppHost builds as a modular monolith (the gateway with every service inside)'
    Invoke-Dotnet $StratumDll monolith off --path $sys
    Invoke-Dotnet build (Join-Path $dsys 'Store.AppHost') -c Release -v q -nologo; Pass 'Aspire AppHost builds (deploys with Docker Compose)'
    # 1.3: what goes to the server, with the real Aspire: the backups next to Keycloak, and the file Docker Compose reads.
    $null = Get-DotnetOutput $StratumDll backoffice off --path $ksrv   # it would be built with npm
    Invoke-Dotnet build (Join-Path $ksrv 'Store.AppHost') -c Release -v q -nologo; Pass 'Aspire AppHost builds (on a server, with Keycloak and the backups)'
    if (Get-Command aspire -ErrorAction SilentlyContinue) {
        $pub = Join-Path $Work 'publish'
        $eap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $before = $env:STRATUM_DEPLOY
        $env:STRATUM_DEPLOY = 'docker'
        $pubOut = & aspire publish --non-interactive --apphost (Join-Path $ksrv 'Store.AppHost\Store.AppHost.csproj') -o $pub 2>&1 | ForEach-Object { "$_" }
        $env:STRATUM_DEPLOY = $before
        $ErrorActionPreference = $eap
        $composePath = Join-Path $pub 'docker-compose.yaml'
        if (Test-Path $composePath) {
            $compose = Get-Content $composePath -Raw
            if ($compose.Contains('backups:') -and $compose.Contains('backup loop') -and $compose.Contains('/backups') -and $compose.Contains('/keycloak')) {
                Pass 'backups: in the file Docker Compose reads on the server'
            } else { Write-Host $compose; Fail 'backups in docker-compose.yaml (1.3)' }
        } else {
            Write-Host '  - backups in docker-compose.yaml skipped: aspire publish did not make it here' -ForegroundColor Yellow
            $pubOut | Select-Object -Last 8 | ForEach-Object { Write-Host "    $_" }
        }
    }
    # 1.6: processes between services, and a copy that signs in to be read, compiled and tested (one with MongoDB).
    foreach ($s in $flOrd, $flPay, $flTic) {
        Invoke-Dotnet test $s -c Release -v q -nologo; Pass "process: $(Split-Path $s -Leaf) builds and its tests pass"
    }
    Invoke-Dotnet build (Join-Path $fl 'Flow.AppHost') -c Release -v q -nologo; Pass 'process: its AppHost builds, with the services'' own clients'
    foreach ($s in $acB, $acP) { Invoke-Dotnet test $s -c Release -v q -nologo; Pass "access: $(Split-Path $s -Leaf) builds and its tests pass" }
    Invoke-Dotnet build (Join-Path $ac 'Padel.Gateway') -c Release -v q -nologo; Pass 'access: its gateway builds'
    # 1.8: the web in its AppHost (with the server's part), and its code written by the real Lienzo.
    Invoke-Dotnet build (Join-Path $wb 'Padel.AppHost') -c Release -v q -nologo; Pass 'web: its AppHost builds, ready for the server'
    $wbReal = Join-Path $Work 'lienzo-real'
    $wbInstall = Get-DotnetOutput tool install Lienzo.Cli --version 0.3.0 --tool-path $wbReal
    if ($LASTEXITCODE -eq 0) {
        $wbPath = $env:PATH
        try { $env:PATH = $wbReal + [System.IO.Path]::PathSeparator + $env:PATH; Invoke-Dotnet $StratumDll web update --path $wb; Invoke-Dotnet $StratumDll web pages add --path $wb } finally { $env:PATH = $wbPath }
        if (-not (Test-Path (Join-Path $wb 'Padel.Web\Lienzo\Paginas\MisReservasPagina.razor'))) { Fail 'web: with Lienzo (1.9)' }
        Invoke-Dotnet build (Join-Path $wb 'Padel.Web') -c Release -v q -nologo; Pass 'web: the pages Lienzo makes from the permissions of the services build'
    } else {
        Write-Host "  - web with the real Lienzo skipped (Lienzo.Cli 0.3.0 isn't on nuget.org)" -ForegroundColor Yellow
    }
    # 1.5: the copies of a system that already existed, compiled and tested (one has a data called From).
    foreach ($s in 'catalog', 'sales') {
        Invoke-Dotnet test (Join-Path $cpw $s) -c Release -v q -nologo; Pass "adopt copy: $s builds and its tests pass"
    }
    # 1.3: the rules over a copy, compiled and tested in both architectures.
    foreach ($s in 'orders', 'shop') {
        Invoke-Dotnet test (Join-Path $rq $s) -c Release -v q -nologo; Pass "rules over a copy: $s builds and its tests pass"
    }
    Invoke-Dotnet build (Join-Path $mrg 'orders') -c Release -v q -nologo
    Invoke-Dotnet build (Join-Path $mrg 'Shop.AppHost') -c Release -v q -nologo; Pass 'merge: the merged service and AppHost build'
    # Migrations on both branches: stratum merge remakes the model snapshot from the merged model (dotnet ef).
    $tools = Join-Path $Work 'tools'
    $null = Get-DotnetOutput tool install dotnet-ef --version '10.*' --tool-path $tools
    if (Test-Path (Join-Path $tools 'dotnet-ef*')) {
        $env:PATH = "$tools;$env:PATH"
        $efm = Join-Path $Work 'merge-ef'
        $efOrders = Join-Path $efm 'orders'
        function Invoke-Ef {
            Push-Location $efOrders
            # "dotnet ef" reads the project before building it: restore first (NETSDK1004 without project.assets.json).
            try {
                Invoke-Dotnet restore src/Orders.Api -nologo -v q
                Invoke-Dotnet ef @args --project src/Orders.Infrastructure --startup-project src/Orders.Api
            } finally { Pop-Location }
        }
        Invoke-Dotnet $StratumDll new Orders -o $efOrders --architecture clean-ddd --package-source $Pkgs
        Invoke-Dotnet $StratumDll add entity Order --path $efOrders --props 'Number:string, Total:decimal'
        Invoke-Ef migrations add Initial
        Invoke-Git $efm init -q | Out-Null; Invoke-Git $efm add -A | Out-Null; Invoke-Git $efm commit -qm base | Out-Null
        Invoke-Git $efm checkout -qb a | Out-Null
        Invoke-Dotnet $StratumDll entity update Order --path $efOrders --props 'Number:string, Total:decimal, Notes:string?'
        Invoke-Dotnet $StratumDll add entity Product --path $efOrders --props 'Name:string'
        Invoke-Ef migrations add AddProduct
        Invoke-Git $efm add -A | Out-Null; Invoke-Git $efm commit -qm a | Out-Null
        Invoke-Git $efm checkout -q main | Out-Null; Invoke-Git $efm checkout -qb b | Out-Null
        Invoke-Dotnet $StratumDll entity update Order --path $efOrders --props 'Number:string, Total:decimal, Priority:int'
        Invoke-Dotnet $StratumDll add entity Shipment --path $efOrders --props 'Carrier:string'
        Invoke-Ef migrations add AddShipment
        Invoke-Git $efm add -A | Out-Null; Invoke-Git $efm commit -qm b | Out-Null
        Invoke-Git $efm checkout -q a | Out-Null; Invoke-Git $efm merge -q b -m b | Out-Null
        $efSnapshot = @((Get-Unmerged $efm) -split "`n" | Where-Object { $_ -like '*ModelSnapshot*' }).Count
        $efOut = Get-DotnetOutput $StratumDll merge --path $efm
        $efCode = $LASTEXITCODE
        $migrations = @(Get-ChildItem (Join-Path $efOrders 'src\Orders.Infrastructure\Migrations') -Name)
        if ($efCode -eq 0 -and -not (Get-Unmerged $efm) -and @($migrations | Where-Object { $_ -match '_(Initial|AddProduct|AddShipment)\.cs$' }).Count -eq 3 `
            -and -not ($migrations | Where-Object { $_ -like '*StratumMerge*' })) {
            Invoke-Ef migrations has-pending-model-changes
            Pass "merge: migrations on both branches ($efSnapshot snapshot in conflict): the snapshot follows the merged model, both migrations stay, nothing pending"
        } else { $efOut | Out-String -Width 400 | Write-Host; Fail 'stratum merge with migrations' }
    } else {
        Write-Host '  - merge with migrations skipped (dotnet-ef could not be installed)' -ForegroundColor Yellow
    }
    # 1.1: services with MongoDB, built and running against a real one (needs Docker and Node.js: it says so when they aren't there).
    # 1.2: with the sign-in on, a test of yours without a user fails with its own reason; with one, everything passes.
    $nwRed = Get-DotnetOutput $StratumDll check --test --path $nw
    [System.IO.File]::WriteAllText((Join-Path $nwTests 'Changes\MineTests.cs'), $nwMine.Replace('CreateClient()', 'CreateAuthenticatedClient()'))
    $nwGreen = Get-DotnetOutput $StratumDll check --test --path $nw
    if ($nwRed.Contains('MineTests.Mine') -and $nwRed.Contains('Actual: Unauthorized') -and $nwGreen.Contains('Todo compila y sus tests pasan')) {
        Pass 'tests: each one that fails says its own reason; with the sign-in on, the generated tests pass'
    } else { $nwRed; $nwGreen; Fail 'the tests with the sign-in on (1.2)' }
    if (-not $SkipE2e -and (Get-Command node -ErrorAction SilentlyContinue)) {
        $eap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { & node (Join-Path $Root 'scripts\mongodb-test.mjs') --stratum $StratumDll --packages $Pkgs 2>&1 | ForEach-Object { "$_" } | Write-Host; $mongoCode = $LASTEXITCODE } finally { $ErrorActionPreference = $eap }
        if ($mongoCode -eq 0) { Pass 'MongoDB: see the list above' } else { Fail 'MongoDB with a real server (1.1)' }
    } else {
        Write-Host '  - MongoDB with a real server skipped (it needs Node.js 22+)' -ForegroundColor Yellow
    }
    if ($SkipE2e) {
        Write-Host '  - end to end skipped (-SkipE2e)' -ForegroundColor Yellow
    } else {
        & (Join-Path $PSScriptRoot 'e2e-test.ps1') -Stratum $StratumDll -Packages $Pkgs
    }

    Write-Host 'Smoke test OK' -ForegroundColor Green
}
finally {
    # Whatever happened, nothing opened here stays running (it would lock the next build).
    foreach ($opened in @($App, $studio, $badApp)) {
        if ($opened -and -not $opened.HasExited) { Stop-Process -Id $opened.Id -Force -ErrorAction SilentlyContinue }
    }
    $Http.Dispose()
    Start-Sleep -Milliseconds 300
    if ($KeepWork) { Write-Host "  (generated services kept in $Work)" } else { Remove-Item $Work -Recurse -Force -ErrorAction SilentlyContinue }
}
