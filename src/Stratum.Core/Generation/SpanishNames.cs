using System.Text.RegularExpressions;

namespace Stratum.Core.Generation;

/// <summary>
/// A proposal of how an English name of the model is said on the web ("Booking" → "Reserva", "PricePerHour" → "Precio por hora"): the web
/// is in Spanish and the code usually isn't. Only what it knows; the person corrects it before anything is made.
/// </summary>
public static partial class SpanishNames
{
    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+")]
    private static partial Regex Words();

    /// <summary>Whole names whose translation isn't the one of their words.</summary>
    private static readonly Dictionary<string, string> Phrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["StartAt"] = "Empieza", ["StartsAt"] = "Empieza", ["StartDate"] = "Empieza el", ["StartTime"] = "Hora de inicio", ["EndAt"] = "Termina", ["EndsAt"] = "Termina",
        ["EndDate"] = "Termina el", ["EndTime"] = "Hora de fin", ["DurationMinutes"] = "Duración (minutos)", ["DurationHours"] = "Duración (horas)", ["DurationDays"] = "Duración (días)",
        ["CreatedAt"] = "Creado", ["UpdatedAt"] = "Cambiado", ["DueDate"] = "Vence el", ["BirthDate"] = "Fecha de nacimiento", ["DateOfBirth"] = "Fecha de nacimiento",
        ["FullName"] = "Nombre completo", ["FirstName"] = "Nombre", ["LastName"] = "Apellidos", ["Surname"] = "Apellidos", ["DisplayName"] = "Nombre", ["UserName"] = "Usuario",
        ["ZipCode"] = "Código postal", ["PostalCode"] = "Código postal", ["TaxId"] = "NIF", ["VatNumber"] = "NIF", ["ImageUrl"] = "Imagen", ["PhotoUrl"] = "Foto", ["PictureUrl"] = "Foto",
        ["PhoneNumber"] = "Teléfono", ["EmailAddress"] = "Correo", ["CustomerEmail"] = "Correo", ["CustomerName"] = "Nombre", ["UnitPrice"] = "Precio por unidad", ["InStock"] = "En existencias",
        ["InProgress"] = "En curso", ["NoShow"] = "No se presentó", ["ShoppingCart"] = "Carrito", ["OrderLine"] = "Línea", ["OrderItem"] = "Artículo", ["LastError"] = "Último error",
        ["MarkSent"] = "Marcar como enviado", ["MarkPaid"] = "Marcar como pagado", ["CheckIn"] = "Entrada", ["CheckOut"] = "Salida", ["ShippedAt"] = "Enviado", ["PaidAt"] = "Pagado",
        ["DeliveredAt"] = "Entregado", ["CancelledAt"] = "Cancelado", ["CanceledAt"] = "Cancelado", ["ConfirmedAt"] = "Confirmado", ["PublishedAt"] = "Publicado", ["Notes"] = "Notas",
    };

    private static readonly Dictionary<string, string> Single = new(StringComparer.OrdinalIgnoreCase)
    {
        // People and places
        ["Customer"] = "Cliente", ["Client"] = "Cliente", ["User"] = "Usuario", ["Player"] = "Jugador", ["Member"] = "Socio", ["Patient"] = "Paciente", ["Doctor"] = "Médico", ["Student"] = "Alumno",
        ["Teacher"] = "Profesor", ["Employee"] = "Empleado", ["Supplier"] = "Proveedor", ["Provider"] = "Proveedor", ["Seller"] = "Vendedor", ["Driver"] = "Conductor", ["Guest"] = "Huésped",
        ["Owner"] = "Propietario", ["Author"] = "Autor", ["Pet"] = "Mascota", ["Club"] = "Club", ["Court"] = "Pista", ["Room"] = "Habitación", ["Hotel"] = "Hotel", ["Shop"] = "Tienda", ["Store"] = "Tienda",
        ["Restaurant"] = "Restaurante", ["Table"] = "Mesa", ["Warehouse"] = "Almacén", ["Location"] = "Ubicación", ["Place"] = "Lugar", ["Venue"] = "Lugar", ["Branch"] = "Sucursal", ["Office"] = "Oficina",
        ["Company"] = "Empresa", ["Team"] = "Equipo", ["Group"] = "Grupo", ["Department"] = "Departamento", ["Vehicle"] = "Vehículo", ["Car"] = "Coche",
        // Things and what is done with them
        ["Booking"] = "Reserva", ["Reservation"] = "Reserva", ["Order"] = "Pedido", ["Product"] = "Producto", ["Item"] = "Artículo", ["Article"] = "Artículo", ["Category"] = "Categoría", ["Brand"] = "Marca",
        ["Payment"] = "Pago", ["Invoice"] = "Factura", ["Receipt"] = "Recibo", ["Ticket"] = "Entrada", ["Event"] = "Evento", ["Appointment"] = "Cita", ["Course"] = "Curso", ["Class"] = "Clase", ["Lesson"] = "Clase",
        ["Session"] = "Sesión", ["Subscription"] = "Suscripción", ["Membership"] = "Abono", ["Plan"] = "Plan", ["Project"] = "Proyecto", ["Task"] = "Tarea", ["Message"] = "Mensaje", ["Comment"] = "Comentario",
        ["Review"] = "Opinión", ["Notification"] = "Aviso", ["Document"] = "Documento", ["Contract"] = "Contrato", ["Report"] = "Informe", ["Request"] = "Solicitud", ["Quote"] = "Presupuesto", ["Offer"] = "Oferta",
        ["Discount"] = "Descuento", ["Coupon"] = "Cupón", ["Shipment"] = "Envío", ["Delivery"] = "Entrega", ["Return"] = "Devolución", ["Cart"] = "Carrito", ["Rental"] = "Alquiler", ["Trip"] = "Viaje", ["Flight"] = "Vuelo",
        ["Route"] = "Ruta", ["Match"] = "Partido", ["Game"] = "Partido", ["Tournament"] = "Torneo", ["Service"] = "Servicio", ["Treatment"] = "Tratamiento", ["Recipe"] = "Receta", ["Dish"] = "Plato", ["Menu"] = "Menú",
        ["Book"] = "Libro", ["Post"] = "Artículo", ["Page"] = "Página", ["Image"] = "Imagen", ["Photo"] = "Foto", ["Picture"] = "Foto", ["File"] = "Archivo", ["Line"] = "Línea", ["Stock"] = "Existencias",
        // Their data
        ["Name"] = "Nombre", ["Title"] = "Título", ["Description"] = "Descripción", ["Summary"] = "Resumen", ["Content"] = "Contenido", ["Text"] = "Texto", ["Note"] = "Nota", ["Email"] = "Correo", ["Mail"] = "Correo",
        ["Phone"] = "Teléfono", ["Mobile"] = "Móvil", ["Address"] = "Dirección", ["Street"] = "Calle", ["City"] = "Ciudad", ["Province"] = "Provincia", ["Region"] = "Región", ["Country"] = "País", ["Website"] = "Web", ["Web"] = "Web",
        ["Price"] = "Precio", ["Cost"] = "Coste", ["Amount"] = "Importe", ["Total"] = "Total", ["Subtotal"] = "Subtotal", ["Tax"] = "Impuesto", ["Currency"] = "Moneda", ["Quantity"] = "Cantidad", ["Units"] = "Unidades",
        ["Number"] = "Número", ["Code"] = "Código", ["Reference"] = "Referencia", ["Sku"] = "Referencia", ["Date"] = "Fecha", ["Time"] = "Hora", ["Hour"] = "Hora", ["Minute"] = "Minuto", ["Minutes"] = "Minutos", ["Day"] = "Día", ["Month"] = "Mes", ["Week"] = "Semana",
        ["Year"] = "Año", ["Duration"] = "Duración", ["Status"] = "Estado", ["State"] = "Estado", ["Type"] = "Tipo", ["Kind"] = "Tipo", ["Level"] = "Nivel", ["Size"] = "Tamaño", ["Color"] = "Color", ["Colour"] = "Color",
        ["Weight"] = "Peso", ["Height"] = "Altura", ["Width"] = "Anchura", ["Length"] = "Longitud", ["Capacity"] = "Capacidad", ["Seats"] = "Plazas", ["People"] = "Personas", ["Guests"] = "Huéspedes", ["Age"] = "Edad", ["Gender"] = "Sexo",
        ["Language"] = "Idioma", ["Rating"] = "Valoración", ["Score"] = "Puntuación", ["Priority"] = "Prioridad", ["Position"] = "Posición", ["Role"] = "Rol", ["Reason"] = "Motivo", ["Subject"] = "Asunto", ["Surface"] = "Superficie",
        ["Floor"] = "Planta", ["Method"] = "Forma", ["Error"] = "Error", ["Retries"] = "Reintentos", ["Indoor"] = "Cubierta", ["Outdoor"] = "Al aire libre", ["Url"] = "Dirección web", ["Link"] = "Enlace", ["License"] = "Licencia", ["Password"] = "Contraseña",
        // States
        ["Pending"] = "Pendiente", ["Draft"] = "Borrador", ["New"] = "Nuevo", ["Open"] = "Abierto", ["Closed"] = "Cerrado", ["Active"] = "Activo", ["Inactive"] = "Inactivo", ["Enabled"] = "Activo", ["Disabled"] = "Desactivado",
        ["Confirmed"] = "Confirmado", ["Cancelled"] = "Cancelado", ["Canceled"] = "Cancelado", ["Completed"] = "Completado", ["Finished"] = "Terminado", ["Placed"] = "Recibido", ["Received"] = "Recibido", ["Accepted"] = "Aceptado",
        ["Approved"] = "Aprobado", ["Rejected"] = "Rechazado", ["Paid"] = "Pagado", ["Unpaid"] = "Sin pagar", ["Refunded"] = "Reembolsado", ["Shipped"] = "Enviado", ["Sent"] = "Enviado", ["Delivered"] = "Entregado", ["Returned"] = "Devuelto",
        ["Failed"] = "Fallido", ["Expired"] = "Caducado", ["Published"] = "Publicado", ["Archived"] = "Archivado", ["Blocked"] = "Bloqueado", ["Suspended"] = "Suspendido", ["Available"] = "Disponible", ["Captured"] = "Cobrado", ["Voided"] = "Anulado",
        ["Low"] = "Baja", ["Medium"] = "Media", ["High"] = "Alta", ["Yes"] = "Sí", ["No"] = "No", ["Other"] = "Otro", ["Cash"] = "Efectivo", ["Card"] = "Tarjeta", ["Transfer"] = "Transferencia", ["Visible"] = "Visible", ["Featured"] = "Destacado",
        // Operations
        ["Confirm"] = "Confirmar", ["Cancel"] = "Cancelar", ["Complete"] = "Completar", ["Finish"] = "Terminar", ["Approve"] = "Aprobar", ["Accept"] = "Aceptar", ["Reject"] = "Rechazar", ["Pay"] = "Pagar", ["Refund"] = "Reembolsar",
        ["Ship"] = "Enviar", ["Send"] = "Enviar", ["Deliver"] = "Entregar", ["Close"] = "Cerrar", ["Reopen"] = "Volver a abrir", ["Activate"] = "Activar", ["Deactivate"] = "Dar de baja", ["Reactivate"] = "Volver a activar",
        ["Publish"] = "Publicar", ["Archive"] = "Archivar", ["Block"] = "Bloquear", ["Unblock"] = "Desbloquear", ["Renew"] = "Renovar", ["Start"] = "Empezar", ["Stop"] = "Parar", ["Pause"] = "Pausar", ["Resume"] = "Continuar", ["Retry"] = "Reintentar",
        ["Assign"] = "Asignar", ["Reschedule"] = "Cambiar la fecha", ["Submit"] = "Enviar", ["Withdraw"] = "Retirar", ["Capture"] = "Cobrar", ["Void"] = "Anular", ["Fail"] = "Marcar como fallido",
    };

    /// <summary>They go after the other word: TotalAmount, "Importe total".</summary>
    private static readonly Dictionary<string, (string Masculine, string Feminine)> Qualities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Total"] = ("total", "total"),
        ["Shipping"] = ("de envío", "de envío"), ["Billing"] = ("de facturación", "de facturación"), ["Delivery"] = ("de entrega", "de entrega"), ["Short"] = ("corto", "corta"), ["New"] = ("nuevo", "nueva"),
        ["Final"] = ("final", "final"), ["Current"] = ("actual", "actual"),
    };

    /// <summary>What it's called in Spanish, or null when it isn't known (or is already Spanish).</summary>
    public static string? Of(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (Word(name) is { } whole)
        {
            return whole;
        }

        var words = Words().Matches(name).Select(m => m.Value).ToList();
        if (words.Count > 1 && words[0] is "Is" or "Has")
        {
            return Of(string.Concat(words.Skip(1)));
        }

        // PricePerHour, OrderNumber, TotalAmount.
        if (words.Count == 3 && words[1].Equals("Per", StringComparison.OrdinalIgnoreCase) && Word(words[0]) is { } what && Word(words[2]) is { } each)
        {
            return $"{what} por {Lower(each)}";
        }

        if (words.Count != 2 || Word(words[1]) is not { } noun)
        {
            return null;
        }

        if (words[0].ToLowerInvariant() is "max" or "maximum" or "min" or "minimum")
        {
            return $"{(words[0].StartsWith("ma", StringComparison.OrdinalIgnoreCase) ? "Máximo" : "Mínimo")} de {Lower(noun)}";   // MaxGuests: "Máximo de huéspedes"
        }

        return Qualities.TryGetValue(words[0], out var quality) ? $"{noun} {(IsFeminine(noun) ? quality.Feminine : quality.Masculine)}"
            : Word(words[0]) is { } of ? $"{noun} de {Lower(of)}" : null;
    }

    /// <summary>"Confirmed" of a "Reserva": "Confirmada".</summary>
    public static string? State(string value, string of) =>
        Of(value) is { } text ? IsFeminine(of) && (text.EndsWith("ado", StringComparison.Ordinal) || text.EndsWith("ido", StringComparison.Ordinal) || text is "Abierto" or "Nuevo" or "Activo" or "Inactivo" or "Devuelto") ? text[..^1] + "a" : text : null;

    /// <summary>"Reserva" → "Reservas", "Ubicación" → "Ubicaciones".</summary>
    public static string Plural(string singular)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(singular);
        // Of "Línea de pedido", the first word.
        if (singular.IndexOf(' ', StringComparison.Ordinal) is > 0 and var space)
        {
            return Plural(singular[..space]) + singular[space..];
        }

        return singular[^1] switch
        {
            's' or 'x' or 'S' => singular,
            'z' => singular[..^1] + "ces",
            'n' when singular.Length > 2 && "áéíóú".IndexOf(singular[^2], StringComparison.Ordinal) is >= 0 and var i => singular[..^2] + "aeiou"[i] + "nes",
            var c when "aeiouáéóAEIOU".Contains(c, StringComparison.Ordinal) => singular + "s",
            _ => singular + "es",
        };
    }

    /// <summary>By its ending, which is right almost always; the person sees it written and corrects it.</summary>
    public static bool IsFeminine(string noun)
    {
        ArgumentNullException.ThrowIfNull(noun);
        var word = noun.Split(' ')[0].ToLowerInvariant();
        return word is not ("día" or "idioma" or "problema" or "programa" or "tema" or "sistema" or "mapa" or "menú")
               && (word.EndsWith('a') || word.EndsWith("ión", StringComparison.Ordinal) || word.EndsWith("dad", StringComparison.Ordinal) || word.EndsWith("tud", StringComparison.Ordinal) || word is "clase" or "imagen" or "foto" or "sucursal" or "calle");
    }

    internal static string Lower(string text) => text.Length > 1 && char.IsUpper(text[1]) ? text : char.ToLowerInvariant(text[0]) + text[1..];

    private static string? Word(string name) => Phrases.TryGetValue(name, out var phrase) ? phrase
        : Single.TryGetValue(name, out var word) ? word
        : Singular(name) is { } one && (Single.TryGetValue(one, out word) || Phrases.TryGetValue(one, out word)) ? Plural(word) : null;

    private static string? Singular(string name) =>
        name.EndsWith("ies", StringComparison.Ordinal) ? name[..^3] + "y"
        : name.EndsWith("sses", StringComparison.Ordinal) || name.EndsWith("shes", StringComparison.Ordinal) || name.EndsWith("ches", StringComparison.Ordinal) ? name[..^2]
        : name.EndsWith('s') && !name.EndsWith("ss", StringComparison.Ordinal) ? name[..^1] : null;
}
