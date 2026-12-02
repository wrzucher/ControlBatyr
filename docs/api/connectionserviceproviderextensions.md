# ConnectionServiceProviderExtensions

Wires asynchronous domain connections to publisher events.

[Library API](index.md) · [Reference](connectionserviceproviderextensions.reference.md)

## Operations

- [ConnectDomains](connectionserviceproviderextensions.reference.md#type-controlbatyr-connectionserviceproviderextensions-connectdomains) — Call once at startup after registering publishers as singletons and building the provider. Each event starts an asynchronous action in a fresh scope; failures are logged.
