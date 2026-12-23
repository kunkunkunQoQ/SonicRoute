# Legacy audio test fixtures

[AudioPathChecks](../AudioPathChecks/) and [MonitoringChecks](../MonitoringChecks/) use these sources for historical regression coverage. The original Core namespaces let the harnesses reuse shared models and helpers. Neither the Full nor the Lite product compiles this directory.

The managed checks replace Windows audio boundaries with fakes. The separate Native checks compile the fixtures against Core and use Windows audio devices. A passing fixture check alone does not verify the current audio engine.

| Product task | Current implementation |
| --- | --- |
| Sessions, volume and mute | [ProductAudio](../../../Native/Product/Audio/ProductAudio.cs), [Endpoints](../../../Native/Audio/Endpoints.cs) |
| App routing | [Routing](../../../Native/Product/Routing/), [Policy](../../../Native/Audio/Policy.cs) |
| Meters and device events | [PanelPeakMeter](../../../Native/Product/Audio/PanelPeakMeter.cs), [DeviceNotificationHub](../../../Native/Audio/DeviceNotificationHub.cs) |
| Microphone state | [ProductMicMonitor](../../../Native/Product/Automation/ProductMicMonitor.cs) |

For current code, see [AudioIdentityChecks](../../../Native/ProductChecks/AudioIdentityChecks/) and [EditionChecks](../../../checks/EditionChecks/).
