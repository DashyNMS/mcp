# Tools

The assistant chooses these itself. You need their names to [turn one off](../how-to/control-access.md#turn-tools-off).

## The network

| Tool | What it answers |
| --- | --- |
| `network_overview` | Devices up and down, alerts by severity, ports down or counting errors |
| `active_alerts` | What's alerting, or what was raised in a window of time |
| `network_events` | What happened across the network, and when |
| `health_overview` | Sensors near or past their limits, worst first |
| `routing_overview` | Every BGP session with problems first, OSPF neighbours that aren't full, and VRFs |
| `wireless_overview` | Access points, clients and signal on every wireless device, problems first, then the worst signal or most errors |
| `poller_status` | Whether LibreNMS's pollers are keeping up, for each poller and poller group, and which devices are overdue a poll |
| `firmware_vulnerabilities` | Which devices run firmware with published vulnerabilities, and which to look at first |
| `top_interfaces`, `top_errors`, `top_devices` | What's busiest or failing |
| `list_groups_and_locations` | Device groups and locations, with how many devices are down |

`poller_status` needs LibreNMS 26.4 or later.

`firmware_vulnerabilities` reads the results of [vulnerability checks](../how-to/check-firmware.md), which are off until you turn them on.

## Devices and ports

| Tool | What it answers |
| --- | --- |
| `find_device` | Find by name, address or MAC, or list by status, group or location |
| `device_health` | Whether a device is all right |
| `device_details` | Inventory, optical modules and their light levels, VLANs, MAC and ARP tables, PoE, wireless, routing and availability |
| `device_sensors` | Temperatures, fans, optical power and the rest |
| `port_status` | A port's state, speed, VLANs, traffic, errors, discards and neighbour |
| `device_neighbours` | What a device is connected to |
| `device_dependencies` | What a device depends on, what would go down with it, and whether it's down itself or behind a fault |
| `port_groups` | A LibreNMS port group's traffic, errors and down ports added up, and its ports with problems first, or every port group |
| `trace_endpoint` | Which switch port an address or MAC is on |
| `device_events` | A device's events, alerts and outages |
| `graph` | A LibreNMS graph as a picture, including a port's errors and discards or PoE power |

`device_dependencies` uses the parents set for each device in LibreNMS. If a device has no parents and nothing has it as a parent, the answer says that its dependencies aren't known.

## Alerts and rules

| Tool | What it answers |
| --- | --- |
| `alert_details` | Why an alert fired, and how often it has |
| `alert_rules` | What each rule watches for, and which are noisiest |
| `acknowledge_alert` | Acknowledges an alert, once you approve it |

`acknowledge_alert` is the only tool that changes anything. It's off until you [turn it on](../how-to/acknowledge-alerts.md).

## Help with DashyNMS

| Tool | What it answers |
| --- | --- |
| `dashynms_help` | How to do something in DashyNMS Desktop, DashyNMS Mobile or this server, from their user guides |

It doesn't read your network, so it's the one tool that needs no LibreNMS. Each answer says which product and release it describes.

## Changes, logs and configuration

| Tool | What it answers | Needs |
| --- | --- | --- |
| `what_changed` | Events, alerts, config changes and messages around a time. Graylog messages are counted for the window asked about, even one in the past | |
| `search_logs` | Log messages | Graylog |
| `config_backup` | A device's configuration backup | Unimus |
| `config_diff` | What changed between two backups | Unimus |
| `recent_config_changes` | Which devices' configuration changed | Unimus |
