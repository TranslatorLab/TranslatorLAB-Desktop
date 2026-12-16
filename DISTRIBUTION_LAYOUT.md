# Standalone package layout

The launcher starts the WinUI app under app/. Engine adapters, fonts and offline runtimes live under resources/. A source checkout does not contain all binary dependencies. Review BUILD.md for inputs.

The local Library directory holds game replicas and translation data. Keep this folder, configuration, logs, credentials and personal models out of distributions. Use only clean staging output. Official signed updates are distributed separately from source.
