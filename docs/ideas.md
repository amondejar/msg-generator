# Ideas para siguientes versiones

Lo que podría hacer Stratum más atractivo para desarrolladores y arquitectos. No es un compromiso: cuando una idea se decide,
pasa al roadmap de la guía (`guia.md`) con su versión. Última revisión: 26/12/2026.

**La idea de fondo:** la IA (o la persona) propone; Stratum genera lo repetitivo siempre igual y **comprueba** el resultado.
Cada idea nueva debería reforzar eso. Si solo añade opciones, espera.

Tamaño: **S** (días), **M** (una versión), **L** (varias versiones).

## Hecho

- **I1 Reglas de arquitectura** e **I2 un solo veredicto**: en la 0.99 (`stratum rules`, `stratum check`).
- **I3 Sin ataduras** (`stratum eject`) e **I4 que se entienda en diez minutos** (README en inglés y `examples/shop`): en la 1.0. Queda un vídeo corto.
- **I10 MongoDB como base de datos por servicio**: en la 1.1.
- **I19 a I23**, lo que salió al llevar padel86 a su servidor: en la 1.2 (paquetes del backoffice, el motivo de cada test, reglas
  de los value objects en el Studio, el inicio de sesión con un `ApiFactory.cs` tuyo, y repositorios en `master`).

## Primero

| # | Idea | Para quién | Tamaño |
|---|---|---|---|
| I16 | **MongoDB, lo que falta**: desplegarlo con `stratum deploy` (réplica con contraseña), «Ver datos» en Bases de datos y el monolito modular. | Los dos | M |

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
| I17 | **Reglas que miran otros datos** antes de crear o cambiar (p. ej. «solo reserva un jugador activo», leyendo su copia local): hoy hay que envolver el caso de uso a mano y registrarlo en `Program.cs`. Salió en padel86. | S |
| I18 | **Cambiar en el Diseño los datos de una copia que ya existe**: el formulario solo sabe crear copias nuevas; hoy se escribe el comando `stratum replica fields` en `diseno.md`. Salió en padel86. | S |
| I15 | **La CLI en inglés**: sus mensajes y los documentos que escribe (especificación, cambios) solo están en español. El Studio ya está en los dos. | M |
| I9 | **JSON flexible dentro de PostgreSQL** para datos sin forma fija: conserva transacciones, migraciones y despliegue. | S |
| I11 | **RabbitMQ** como broker, además de Kafka y Azure Service Bus. | M |
| I12 | **Kubernetes** como destino de `stratum deploy`, apoyado en lo que ya trae Aspire (Helm). | M |
| I13 | **Multi-tenant**: varios clientes en el mismo sistema, con sus datos separados. | L |
| I14 | **Calidad de los tests** (mutaciones con Stryker.NET): si los tests de un requisito fallan de verdad cuando el código está mal. | M |
| I15 | **Copias de seguridad** de las bases de datos en el despliegue a un servidor propio, con su prueba de restaurar. | M |

## Descartadas por ahora

- **Cosmos DB**: solo en Azure, transacciones dentro de una partición y sin migraciones. Se revisa si aparece un cliente en Azure.
- **Un agente de IA propio**: ya hay muchos y buenos. Mejor ser lo que cualquiera de ellos usa (MCP) para no equivocarse.
