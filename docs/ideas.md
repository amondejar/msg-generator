# Ideas para siguientes versiones

Lo que podría hacer Stratum más atractivo para desarrolladores y arquitectos. No es un compromiso: cuando una idea se decide,
pasa al roadmap de la guía (`guia.md`) con su versión. Última revisión: 30/12/2026.

**La idea de fondo:** la IA (o la persona) propone; Stratum genera lo repetitivo siempre igual y **comprueba** el resultado.
Cada idea nueva debería reforzar eso. Si solo añade opciones, espera.

Tamaño: **S** (días), **M** (una versión), **L** (varias versiones).

## Hecho

- **I1 Reglas de arquitectura** e **I2 un solo veredicto**: en la 0.99 (`stratum rules`, `stratum check`).
- **I3 Sin ataduras** (`stratum eject`) e **I4 que se entienda en diez minutos** (README en inglés y `examples/shop`): en la 1.0. Queda un vídeo corto.
- **I10 MongoDB como base de datos por servicio**: en la 1.1.
- **I19 a I23**, lo que salió al llevar padel86 a su servidor: en la 1.2 (paquetes del backoffice, el motivo de cada test, reglas
  de los value objects en el Studio, el inicio de sesión con un `ApiFactory.cs` tuyo, y repositorios en `master`).
- **I17, I18, I24 e I25**, y las **copias de seguridad** del servidor: en la 1.3 (condiciones sobre la copia de otro servicio, cambiar
  esa copia en el Diseño, el editor que restaura los paquetes que faltan y avisos del mapa de eventos que no asustan).
- **Leer un sistema que ya existe** y **copiar uno de sus servicios**: en la 1.4 y la 1.5 (`stratum adopt`).
- **I6 Procesos entre servicios** e **I26 servicios que se identifican entre ellos**: en la 1.6 (`stratum process`, y un cliente de Keycloak por servicio).
- **I29 Permisos**: roles por acción, solo lo suyo y lecturas públicas: en la 1.7 (`stratum access`).
- **I30 Una web pública con [Lienzo](https://github.com/amondejar/lienzo-generator)** y el registro de clientes: en la 1.8 (`stratum web`).
- **Las páginas de esa web, propuestas según los permisos**, y una lista de cómo está cada una: en la 1.9 (`stratum web pages`).

## Primero

| # | Idea | Para quién | Tamaño |
|---|---|---|---|
| I28 | **Convivir mientras se cambia**: pasar los datos de la base original a la copia, que las dos escuchen los mismos eventos y que el gateway mande cada ruta a la vieja o a la nueva. Lo siguiente a la copia (1.5). | Los dos | L |
| I31 | **La web, al día con un clic**: cuando un servicio cambia, decir qué páginas se han quedado atrás (un campo nuevo, uno que ya no está) y arreglarlas. | Los dos | M |
| I32 | **Lienzo con datos de verdad**: con el sistema en marcha, diseñar viendo lo que hay en los servicios y no datos inventados. | Los dos | M |
| I16 | **MongoDB, lo que falta**: desplegarlo con `stratum deploy` (réplica con contraseña), «Ver datos» en Bases de datos y el monolito modular. | Los dos | M |

## Después

| # | Idea | Para quién | Tamaño |
|---|---|---|---|
| I5 | **Arquitectura viva**: diagramas C4 generados del modelo (Mermaid, LikeC4 o Structurizr), las «Decisiones» de cada cambio como ADR al archivarlo, y exportar el sistema a EventCatalog. | Arquitecto | M |
| I8 | **Datos personales (RGPD)**: marcar un dato como personal; fuera de los logs, exportar y borrar o anonimizar lo de una persona en todos los servicios, con sus réplicas. | Los dos | M |

## Más opciones, si alguien las pide

| # | Idea | Tamaño |
|---|---|---|
| I15 | **La CLI en inglés**: sus mensajes y los documentos que escribe (especificación, cambios) solo están en español. El Studio ya está en los dos. | M |
| I9 | **JSON flexible dentro de PostgreSQL** para datos sin forma fija: conserva transacciones, migraciones y despliegue. | S |
| I11 | **RabbitMQ** como broker, además de Kafka y Azure Service Bus. | M |
| I12 | **Kubernetes** como destino de `stratum deploy`, apoyado en lo que ya trae Aspire (Helm). | M |
| I13 | **Multi-tenant**: varios clientes en el mismo sistema, con sus datos separados. | L |
| I14 | **Calidad de los tests** (mutaciones con Stryker.NET): si los tests de un requisito fallan de verdad cuando el código está mal. | M |

## Descartadas por ahora

- **Cosmos DB**: solo en Azure, transacciones dentro de una partición y sin migraciones. Se revisa si aparece un cliente en Azure.
- **Un agente de IA propio**: ya hay muchos y buenos. Mejor ser lo que cualquiera de ellos usa (MCP) para no equivocarse.
