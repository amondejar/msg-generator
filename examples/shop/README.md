# A shop with two services

An order is placed and later confirmed. When it's confirmed, shipping prepares its shipment, once, even if the event arrives
twice or shipping was down at that moment. Read it and run it in about ten minutes, plus the first download of the Docker images.

```
frontend ──► gateway ──► orders ── OrderConfirmed (Kafka) ──► shipping
                            └► its database                       └► its database
```

## 1. Make it

You need the .NET 10 SDK and, to run it, Docker.

Clone this repository and, in `examples/shop`:

```bash
dotnet tool install -g StratumKit.Cli
bash create.sh ~/shop
```

```powershell
powershell -ExecutionPolicy Bypass -File create.ps1 -Shop $HOME\shop
```

The script only runs `stratum` commands; [read it](create.sh). These are the ones that matter:

```bash
stratum add entity Order --props "Number:string, Address:string, Total:decimal, Status:OrderStatus" --path orders
stratum entity lifecycle Order --state Status --transition "Confirm: Placed -> Confirmed" --path orders
stratum entity operation publish Order Confirm --path orders         # orders tells everyone
stratum subscribe orders Order.Confirmed --path shipping             # shipping listens
stratum handler Order.Confirmed --from shipment.json --apply --path shipping
stratum rules add never orders shipping --because "Orders must work without shipping"
```

In the browser it's the same, with forms and an event map: `stratum studio --path ~/shop`.

## 2. Look at three files

**The operation**, `orders/src/Orders.Domain/Orders/Order.Confirm.cs`. It's yours: write your rule here. That the order has to
be `Placed`, and becomes `Confirmed`, is in the generated half.

**The handler**, `shipping/src/Shipping.Application/Events/Orders/OrderConfirmedHandler.cs`. Written from
[shipment.json](shipment.json), and yours from then on:

```csharp
if (await shipments.ExistsAsync(integrationEvent.Id, cancellationToken))
{
    return;   // the same event again: already done
}

shipments.Add(Shipment.Create(
    orderId: integrationEvent.Id,
    label: label.Length > 200 ? label[..200] : label));
```

There is no `SaveChanges`, no Kafka and no retry in it: the shipment and the mark "this event is done" are saved in one
transaction by the inbox, and `OrderConfirmed` left orders in the same transaction as the order, through the outbox.

**The rules**, `stratum.rules.json`: what must stay true, with its reason.

## 3. Run it

```bash
cd ~/shop
dotnet run --project Shop.AppHost      # databases, Kafka, both services, the gateway and the dashboard
```

The terminal prints the address of the dashboard. When everything there is running, in another terminal:

```bash
stratum scenario run --path ~/shop
```

It runs [a scenario](scenarios/confirmed-order-ships.scenario.json): places an order, confirms it, waits until shipping has
handled the event, and checks that the same order can't be confirmed twice (422). Then see the shipment through the gateway:

```bash
curl http://localhost:5521/api/v1/shipments
```

## 4. Break it on purpose

Make orders depend on shipping, which the rule forbids:

```bash
stratum events on Shipment --path shipping
stratum subscribe shipping Shipment.Created --path orders
stratum check
```

`stratum check` fails, with the rule and its reason. Go back with `stratum unsubscribe Shipping Shipment --path orders`.

## 5. Leave whenever you want

```bash
stratum eject --path ~/shop --output ~/shop-without-stratum
```

The same system as an ordinary .NET solution, in another folder. Nothing in it needs Stratum.
