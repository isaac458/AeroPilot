# Extending provider adapters

Provider registration currently happens in source code. Implement a planner with a `decide` method matching `PlannerProvider` in `providers/base.py`. Register its factory using `ProviderDefinition` and `ProviderRegistry` in `providers/registry.py`.

The factory receives settings and the session key. Return an adapter that accepts the observation, goal and history and returns a validated `Decision`. Support cancellation where the transport allows it. Implement `close` to release transport resources.

Add model catalog parsing in `providers/catalog.py` if the service exposes it. Leave capabilities unknown when the service does not report them. Test the adapter with a simulated transport and an optional live test.

Runtime installation of external plugins is not available in this release.
