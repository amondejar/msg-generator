# Ideas para siguientes versiones

Lo que podría hacer Stratum más atractivo para desarrolladores y arquitectos. No es un compromiso: cuando una idea se decide,
pasa al roadmap del README con su versión. Última revisión: 24/12/2026.

**La idea de fondo:** la IA (o la persona) propone; Stratum genera lo repetitivo siempre igual y **comprueba** el resultado.
Cada idea nueva debería reforzar eso. Si solo añade opciones, espera.

Tamaño: **S** (días), **M** (una versión), **L** (varias versiones).

## Hecho

- **I1 Reglas de arquitectura** e **I2 un solo veredicto**: en la 0.99 (`stratum rules`, `stratum check`).

## Primero

| # | Idea | Para quién | Tamaño |
|---|---|---|---|
| I10 | **MongoDB como base de datos por servicio**, solo en servicios nuevos. La prueba previa ya está (`docs/pruebas/mongodb`): con su resultado se decide qué se genera. Sin migraciones, y necesita modo réplica para las transacciones. | Los dos | L |
| I3 | **Sin ataduras** (`stratum eject`): quitar Stratum y quedarse con un proyecto .NET normal que compila, con su prueba en el CI. | Los dos | S |
| I4 | **Que se entienda en diez minutos**: README en inglés, sistema de ejemplo publicado (padel86), vídeo corto. Revisar la nota sobre el nombre del principio del README, que quedó mal tras el cambio de nombre. | Quien no lo conoce | S |

## Después

| # | Idea | Para quién | Tamaño |
|---|---|---|---|
| I5 | **Arquitectura viva**: diagramas C4 generados del modelo (Mermaid, LikeC4 o Structurizr), las «Decisiones» de cada cambio como ADR al archivarlo, y exportar el sistema a EventCatalog. | Arquitecto | M |
| I6 | **Procesos entre servicios (sagas)**: diseñar «reservar → pagar → confirmar; si falla o caduca, cancelar» con formulario, estado guardado, tiempos límite y compensaciones. Sobre el outbox/inbox que ya hay. | Desarrollador | L |
| I7 | **Entrar en un sistema que ya existe** (`stratum adopt`): primero solo leer un servicio .NET (API, eventos, entidades de EF) para verlo en el mapa y comprobar sus contratos, sin tocar su código. | Los dos | L |
| I8 | **Datos personales (RGPD)**: marcar un dato como personal; fuera de los logs, exportar y borrar o anonimizar lo de una persona en todos los servicios, con sus réplicas. | Los dos | M |

## Más opciones, si alguien las pide

| # | Idea | Tamaño |
|---|---|---|
| I9 | **JSON flexible dentro de PostgreSQL** para datos sin forma fija: conserva transacciones, migraciones y despliegue. | S |
| I11 | **RabbitMQ** como broker, además de Kafka y Azure Service Bus. | M |
| I12 | **Kubernetes** como destino de `stratum deploy`, apoyado en lo que ya trae Aspire (Helm). | M |
| I13 | **Multi-tenant**: varios clientes en el mismo sistema, con sus datos separados. | L |
| I14 | **Calidad de los tests** (mutaciones con Stryker.NET): si los tests de un requisito fallan de verdad cuando el código está mal. | M |
| I15 | **Copias de seguridad** de las bases de datos en el despliegue a un servidor propio, con su prueba de restaurar. | M |

## Descartadas por ahora

- **Cosmos DB**: solo en Azure, transacciones dentro de una partición y sin migraciones. Se revisa si aparece un cliente en Azure.
- **Un agente de IA propio**: ya hay muchos y buenos. Mejor ser lo que cualquiera de ellos usa (MCP) para no equivocarse.
