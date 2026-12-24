# The shop of examples/shop/README.md, from nothing: two services, an event between them, a gateway and the rules.
#   powershell -ExecutionPolicy Bypass -File create.ps1 [-Shop <folder>] [-StratumDll <path to stratum.dll>]
param([string]$Shop = 'shop', [string]$StratumDll = '')
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
if (Test-Path $Shop) { throw "$Shop already exists: choose another folder." }

function s {
    Write-Host "> stratum $args"
    $before = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'   # Windows PowerShell 5.1 turns what a program writes to stderr into errors
    try {
        if ($StratumDll) { $out = & dotnet $StratumDll @args 2>&1 | ForEach-Object { "$_" } }
        else { $out = & stratum @args 2>&1 | ForEach-Object { "$_" } }
        $code = $LASTEXITCODE
    } finally { $ErrorActionPreference = $before }
    if ($code -ne 0) { $out | Write-Host; throw "stratum $args" }
}

$null = New-Item -ItemType Directory -Path $Shop
$folder = (Resolve-Path $Shop).Path
Push-Location $folder
try {
    # 1. Orders: an order is placed, and later confirmed.
    s new Orders -o orders --architecture clean-ddd
    s enum add OrderStatus --values 'Placed, Confirmed' --path orders
    s add entity Order --props 'Number:string, Address:string, Total:decimal, Status:OrderStatus' --path orders
    s rule set Order.Total --min 0.01 --path orders
    s entity operation add Order Confirm --path orders
    s entity lifecycle Order --state Status --transition 'Confirm: Placed -> Confirmed' --path orders
    s messaging on --broker kafka --path orders
    s entity operation publish Order Confirm --path orders

    # 2. Shipping: when an order is confirmed, it prepares its shipment. Only one, even if the event arrives twice.
    s new Shipping -o shipping --architecture clean-ddd
    s add entity Shipment --props 'OrderId:guid, Label:string' --path shipping
    s messaging on --broker kafka --path shipping
    s subscribe orders Order.Confirmed --path shipping
    s handler Order.Confirmed --from (Join-Path $here 'shipment.json') --apply --path shipping

    # 3. The system: one address for the frontend, everything started together, and what must stay true.
    s aspire --name Shop
    s gateway on
    s rules init
    s rules add never orders shipping --because 'Orders must work without shipping'
    $null = New-Item -ItemType Directory -Path scenarios
    Copy-Item (Join-Path $here 'scenarios\*.json') scenarios
    s scenario check
    s check
} finally { Pop-Location }

Write-Host ''
Write-Host "The shop is in $folder. Start it:  cd `"$folder`"; dotnet run --project Shop.AppHost"
