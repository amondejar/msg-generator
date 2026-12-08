# Backoffice de {{System}}

Panel de gestión del sistema, generado por Stratum desde los `stratum.json` de sus servicios: un listado, un detalle y
un formulario por entidad, y un botón por cada operación del agregado. React + TypeScript + Vite.

## Arrancarlo

Con el sistema: `aspire run` en la carpeta del sistema. Aspire instala los paquetes (`npm install`), arranca Vite y el
gateway lo sirve en **`/backoffice/`** (la dirección del gateway: mira el dashboard de Aspire). Se inicia sesión con el
proveedor de identidad del gateway (en local, el Keycloak del sistema: usuario `demo`, contraseña `demo`).

Hace falta Node.js 22 o posterior.

## Desplegarlo

```bash
npm run build      # comprueba los tipos y lo deja en ../{{Gateway}}/wwwroot/backoffice
```

El gateway sirve esa carpeta en `/backoffice/`, así que se despliega con él.

## Qué es de Stratum y qué es tuyo

| Archivos | De quién |
| --- | --- |
| `src/stratum/*.g.*` | De Stratum: se regeneran con `stratum aspire` o `stratum backoffice`. No los edites. |
| `src/stratum/api/*.g.ts` | Un cliente tipado de la API de cada servicio, para tus propias páginas. |
| `src/custom/` | Tuyo: título, páginas propias, páginas de una entidad, cómo se ve o se edita un campo, estilos. |
| `package.json`, `vite.config.ts`, `index.html`, `src/main.tsx` | Tuyos: Stratum los crea una vez. |

Cómo se ve una entidad sin escribir código (columnas, campo que nombra cada fila, ocultos, etiquetas, grupos):

```bash
stratum backoffice entity Order --display Number --columns "Number, CustomerId, Total" --label "Number=Nº de pedido"
```
