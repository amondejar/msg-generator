import type { Customizations } from "../stratum/types.g";

/**
 * Your changes to the backoffice of {{System}}. Stratum created this file once and never touches it again.
 *
 * - title: the name at the top of the menu.
 * - routes: pages of your own (a report, a dashboard), in the menu.
 * - pages: replace a page of an entity (its list, detail or form) with yours. The key is "<service>.<Entity>".
 * - cells: how a field is shown in lists and details. The key is "<service>.<Entity>.<field>".
 * - fields: how a field is edited in the form (same key).
 *
 * The typed client of each service is in ../stratum/api (import { orders } from "../stratum/api/index.g").
 * How each entity is shown without code: stratum backoffice entity <Entity> --display, --columns, --hide, --label, --groups.
 */
export const custom: Customizations = {
  // title: "Mi backoffice",
  // routes: [{ path: "/informes/ventas", label: "Ventas", element: <Ventas /> }],
  // pages: { "orders.Order": { detail: (props) => <MyOrder id={props.id} /> } },
  // cells: { "orders.Order.total": ({ value }) => <strong>{String(value)} €</strong> },
};
