# Providers and model selection

Open **Settings → Provider** to select a provider, endpoint and model. The model catalog can be refreshed when the provider supports listing. A catalog entry does not guarantee support for structured output.

## Gemini routing

With Gemini routing enabled, AeroPilot shares one HTTP client across roles.

| Role | Default model | Use |
| --- | --- | --- |
| Action | gemini-3.1-flash-lite | Routine desktop decisions |
| Vision | gemini-3.1-flash-lite | Requests to describe or locate screen content |
| Reasoning | gemini-3.6-flash | Complex initial plans and recovery |
| Verification | gemini-3.1-flash-lite | Check visible results after actions |
| Live | gemini-live-1 | Optional voice conversation and transcription |

A role is selected from the request and task state. The screen image and relevant window context go to the selected model when sharing is enabled. Verification adds a request after action sequences. The timeline reports measured request durations.

Model availability and quotas depend on the account. Change role IDs in Settings if needed. An optional fallback model on the same endpoint can handle temporary connection errors, rate limits and server errors. Cancellation and invalid responses do not trigger fallback.

## Other providers

OpenAI, Anthropic, OpenRouter and compatible endpoints have separate adapters. OpenAI Realtime images require the official OpenAI endpoint. Catalog capability metadata can be incomplete.

## Named profiles

Settings → Profiles saves names, protocols, base URLs and model IDs. Add, edit or remove profiles and assign them to vision, reasoning, verification or audio. The main provider handles actions. Audio profiles currently support Gemini Live and OpenAI Realtime on their official endpoints.

For each cloud profile, use **Use as main** and enter its key on the Provider page. Save and repeat for other profiles. Keys are available during the current application session. Profile files contain the nonsecret configuration.

Chat Completions supports compatible chat endpoints. Compatible uses the Responses adapter. Anthropic uses Messages. The selected endpoint must support the adapter's image and structured-output formats. Models → Refresh lists models when the service supports it.

New adapters can be registered in source through `ProviderDefinition` in `providers/registry.py`. Runtime installation of external plugins is not implemented.

The Local commands provider supports a limited set of explicit application-opening and Notepad commands without a cloud key. It does not provide general screen reasoning.

## References

[Gemini models](https://ai.google.dev/gemini-api/docs/models), [OpenAI compatibility](https://ai.google.dev/gemini-api/docs/openai), [Gemini Live](https://ai.google.dev/gemini-api/docs/live).

