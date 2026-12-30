# Prueba: una web pública (Lienzo) delante de los servicios

29/12/2026. Una web Blazor escrita a mano, con componentes de Radzen 13.9, para fijar qué debe generar Lienzo y qué cambia en
Stratum. Se hizo con la tienda de `examples/shop`: gateway generado en modo BFF, Keycloak 26.4 y Orders con autenticación. La web no
llega al navegador más que por el gateway (`Gateway:Frontend:Url`). Orders guardaba en memoria, sin PostgreSQL ni Aspire.

## Funciona

- Entrar, ver, buscar, crear y confirmar un pedido, con **páginas hechas en el servidor y sin conexión permanente**. También sin JavaScript.
- **La sesión**: el gateway añade el token del usuario a cada petición; la web lo valida (JwtBearer) y lo pasa al servicio. No guarda nada.
- **El token caducado**: con un formulario abierto más tiempo del que dura el token, al enviarlo el gateway lo renueva y se guarda.
- Una página con `[Authorize]` manda a `/bff/login?returnUrl=…` y vuelve.
- Las reglas del servicio (400 por campo) se ven junto al formulario.

## No funciona, y qué hacer

| Qué pasa | Arreglo | Dónde |
|---|---|---|
| Todos los formularios dan 400: el gateway quita **todas** las cookies y Blazor necesita la suya contra falsificaciones | Hacia el frontend, quitar solo las del gateway (`<sistema>.…`). A los servicios, ninguna, como hoy | Stratum (hecho en la 1.7) |
| Cualquier usuario que entra ve y confirma pedidos de otros | Permisos por operación y «solo lo suyo», en el servicio | Stratum (hecho en la 1.7) |
| Un botón con `Click` no hace nada | Enlaces (`<a>` con las clases de Radzen) y botones de envío | Lienzo |
| `RadzenNumeric`: «12,50» se guarda como **1250**, sin aviso. Blazor lee los formularios con formato inglés, sea cual sea el idioma | Campo de texto (`inputmode="decimal"`) y lectura propia: coma o punto, y si hay más de un separador se pide de nuevo | Lienzo |
| `RadzenDatePicker`: 05/02 (5 de febrero) se guarda como **2 de mayo**, y el calendario no se abre | `<input type="date">` con las clases de Radzen | Lienzo |
| `RadzenCheckBox` no se marca y `RadzenDropDown` no se abre | `<input type="checkbox">` y `<select>` | Lienzo |
| `<input type="number">` depende del idioma del navegador: en inglés, «12,50» se convierte en 1250 al escribirlo | No usarlo para importes | Lienzo |
| Al desplegar una versión nueva, los formularios ya abiertos dan 400 (las claves se van con el contenedor) | Guardar las claves de Data Protection fuera del contenedor | Stratum (hecho en la 1.8) |

`RadzenTextBox`, `RadzenTextArea`, `RadzenFormField`, `RadzenText`, `RadzenCard`, `RadzenLink`, `RadzenBadge` y `RadzenAlert` (sin cerrar) sirven tal cual.

## Lo que debe generar Lienzo

1. `AddRazorComponents()` **sin** `AddInteractiveServerComponents`, y páginas sin `@rendermode`.
2. Formularios: `method="post"`, `@formname`, `<AntiforgeryToken />`, `Name` igual al dato y `[SupplyParameterFromForm]`. Tras guardar, redirigir, para que recargar no repita.
3. Listas: búsqueda y página en la dirección (`?buscar=…&pagina=2`), con un formulario `get` y enlaces.
4. Una página marcada «solo con sesión» lleva `[Authorize]`; los enlaces a `/bff/…`, `data-enhance-nav="false"`.
5. `UseForwardedHeaders` (también el host): sin eso, tras guardar podría mandar a la dirección interna.

## Sin probar

Los paquetes de nuget.org, Aspire, PostgreSQL, el despliegue con Docker y HTTPS, y Windows.
