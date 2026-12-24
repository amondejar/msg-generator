#!/usr/bin/env bash
# The shop of examples/shop/README.md, from nothing: two services, an event between them, a gateway and the rules.
#   bash create.sh [folder]        (by default, ./shop; it must not exist)
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SHOP="${1:-shop}"
read -r -a STRATUM <<<"${STRATUM:-stratum}"      # or STRATUM="dotnet <path>/stratum.dll"
[[ ! -e "$SHOP" ]] || { echo "$SHOP already exists: choose another folder."; exit 1; }
s() { echo "> stratum $*"; "${STRATUM[@]}" "$@" >"$LOG" 2>&1 || { cat "$LOG"; exit 1; }; }
LOG="$(mktemp)"; trap 'rm -f "$LOG"' EXIT
mkdir -p "$SHOP"; SHOP="$(cd "$SHOP" && pwd)"; cd "$SHOP"

# 1. Orders: an order is placed, and later confirmed.
s new Orders -o orders --architecture clean-ddd
s enum add OrderStatus --values "Placed, Confirmed" --path orders
s add entity Order --props "Number:string, Address:string, Total:decimal, Status:OrderStatus" --path orders
s rule set Order.Total --min 0.01 --path orders
s entity operation add Order Confirm --path orders
s entity lifecycle Order --state Status --transition "Confirm: Placed -> Confirmed" --path orders
s messaging on --broker kafka --path orders
s entity operation publish Order Confirm --path orders

# 2. Shipping: when an order is confirmed, it prepares its shipment. Only one, even if the event arrives twice.
s new Shipping -o shipping --architecture clean-ddd
s add entity Shipment --props "OrderId:guid, Label:string" --path shipping
s messaging on --broker kafka --path shipping
s subscribe orders Order.Confirmed --path shipping
s handler Order.Confirmed --from "$HERE/shipment.json" --apply --path shipping

# 3. The system: one address for the frontend, everything started together, and what must stay true.
s aspire --name Shop
s gateway on
s rules init
s rules add never orders shipping --because "Orders must work without shipping"
mkdir -p scenarios && cp "$HERE"/scenarios/*.json scenarios/
s scenario check
s check

echo
echo "The shop is in $SHOP. Start it:  cd \"$SHOP\" && dotnet run --project Shop.AppHost"
