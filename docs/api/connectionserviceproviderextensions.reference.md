# ConnectionServiceProviderExtensions reference

[Library API](index.md) · [Overview](connectionserviceproviderextensions.md)

## Operations

<a id="type-controlbatyr-connectionserviceproviderextensions"></a>

### ConnectionServiceProviderExtensions

[Source](../../src/ControlBatyr.Connections/ConnectionServiceProviderExtensions.cs)

Wires asynchronous domain connections to publisher events.

<a id="type-controlbatyr-connectionserviceproviderextensions-connectdomains"></a>

#### ConnectDomains

Call once at startup after registering publishers as singletons and building the provider. Each event starts an asynchronous action in a fresh scope; failures are logged.

[Source](../../src/ControlBatyr.Connections/ConnectionServiceProviderExtensions.cs)

**Parameters**

| Name | Type |
| --- | --- |
| services | IServiceProvider |
| assemblies | Assembly[] |
