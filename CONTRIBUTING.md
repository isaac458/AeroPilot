# Contributing

Use 64-bit Python 3.11 on Windows. Install the dependencies described in [build](docs/build.md). Run the automated tests before submitting changes.

For headless UI tests, set `QT_QPA_PLATFORM=offscreen`. Keep live provider tests opt-in and use synthetic inputs. Record the machine, model, result and any limits when reporting a live test.

Provider adapters belong in `providers/`. Desktop operations belong in `computer/`. Keep GUI updates on the Qt thread and preserve existing interruption behavior.
