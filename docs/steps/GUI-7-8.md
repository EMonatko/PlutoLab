# GUI steps 7 and 8: polish, integration tests, documentation

- Collapsible sidebar, splitter, graph-only and full-screen modes, channel colours, per-channel RF outline.
- Waterfall scale and history settings fold away; both views checked at 1440×900, the analyzer also at 1024×700.
- [User guide](../USER_GUIDE.md).

Test coverage asked for by the GUI plan: unit conversion, dynamic limits, marker tracking, waterfall bounds, pulse
figures, preview accuracy, shared-LO conflict, RF off behaviour, local, remote and simulated connections.

## Still open

- Hand use of every control, keyboard, mouse drag and splitter.
- High-DPI and Linux appearance of the new screens; the Linux container was not rerun for this work.
- Automatic RF off when a controlling client disconnects (ownership loss) is **not** implemented.
