# Accounts and permissions

## Make a LibreNMS token

1. In LibreNMS, create a user for the assistant, with read-only access.
2. Open the settings menu and choose **API → API Tokens**.
3. Create a token for that user and copy it.

Use a separate user so you can revoke its token without affecting anyone else. The server never changes anything with this token, and a read-only user means LibreNMS would refuse if it tried.

## Choose what it can see

The assistant sees exactly what that user can see. Give it access to all devices, or only to some. When something is refused, the answer says you don't have permission instead of calling it empty.

## See every sensor

LibreNMS gives its network-wide sensor list only to users with the **global read** role or, where roles can be customised, the `sensor.view` permission. Without it, a question across the whole network is answered device by device and says how many devices it covers.

## See the pollers

LibreNMS has separate permissions for viewing pollers, viewing poller groups and viewing every device. `poller_status` answers with what the user may see and names the rest as missing.

## See port groups

From LibreNMS 26.12, seeing a port group's ports needs permission to view port groups. `port_groups` names what it was refused as missing. Ports the user can't see are left out, so a group can look smaller than it is.

## Acknowledge alerts

[Acknowledging](../how-to/acknowledge-alerts.md) uses a second user, so the first stays read-only. In LibreNMS 26.10 and later it needs permission to view and update alerts, and access to the devices whose alerts it may acknowledge. Give it nothing else. Older versions let only an administrator acknowledge through the API, so there the second user has to be one, and its token needs keeping as safe as an administrator's password. The server uses its token only to check the connection, acknowledge what a person has approved, and read those alerts before and after.

## Unimus and Graylog

Use a read-only account or token in each. See [Add Unimus and Graylog](../how-to/add-unimus-and-graylog.md).
