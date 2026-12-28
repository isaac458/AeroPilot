# Troubleshooting

## Setup needed

Select Gemini in Settings → Provider and enter an API key. Keys entered in Settings last for the current session. For screen tasks, enable local observation and sharing, then select a target window or Desktop.

## Slow responses

Check the activity timeline for model request durations. Network latency, service load, quotas and model choice affect response time. Use the lightweight action model for routine tasks and reserve the reasoning model for complex work. Verification adds a request after actions.

## Gemini reports an error

Check the selected model IDs, API access, quota and endpoint. A configured fallback must be available on the same endpoint. Live audio needs its own model and audio consent.

## A window cannot be focused

Select the target window manually and resume. Applications differ in focus and accessibility behavior.

If a selected window was closed or minimized, choose an open window or Desktop from the target list and send the task again. AeroPilot clears the unavailable selection without automatically sharing the entire desktop.

## Microphone does not work

Choose an input device under Settings → Voice. Physical microphone input still requires a live test on the user's device.

## Portable launch fails

Extract the complete ZIP. Keep the executable alongside its `_internal` directory. Inspect the startup report for a development build.

