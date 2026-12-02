using ControlBatyr.Requirements;
using PackageSmoke.Catalog;

namespace PackageSmoke;

internal static class LibraryRequirements
{
    [Requirement<TicketCatalog>(nameof(TicketCatalog.Description))]
    internal static void Catalog_description_identifies_the_event()
    {
        if (new TicketCatalog().Description != "**Fictional event**")
        {
            throw new InvalidOperationException("The catalog description must identify the event.");
        }
    }
}
