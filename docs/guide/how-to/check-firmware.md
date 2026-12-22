# Check firmware for known vulnerabilities

The assistant can tell you which devices run firmware that a published vulnerability (a CVE) covers. It needs a daily check that's off until you turn it on.

If you use DashyNMS Desktop or DashyNMS Mobile, turn checks on in the app instead. Its answers come from the app's own results.

## Decide whether to share versions with NVD

To compare firmware, the server sends each vendor, product and firmware version you run to NIST's National Vulnerability Database (NVD). It never sends a device's name or address. [Privacy](../reference/privacy.md#vulnerability-checks) has the details.

## Turn checks on

Set both of these, then restart the server:

```text
MCP_VULNERABILITY_CHECKS=accept-nvd-disclosure
MCP_VULNERABILITY_DIR=/data
```

The folder must be one the server can write to. In Docker, put it in a volume so results survive a restart.

The first check starts straight away. NVD limits how fast it can be asked, so a network with many different firmware versions can take an hour or more. Its results appear together when it finishes. Until then, answers say that devices have no result yet.

## Ask about it

- Which devices does CVE-2026-12345 affect?
- Is edge-1's firmware vulnerable?
- Which vulnerabilities should we look at first?
- Which devices couldn't be checked, and why?

## Read the answers

- **Potential** means the firmware version is in the range NVD published. It doesn't mean the affected feature is in use, or that the device has been compromised.
- **Uncertain** means there wasn't enough evidence to decide, such as a hardware model that isn't known.
- **Known exploited** means CISA has seen the vulnerability used somewhere. It says nothing about your devices.
- **No known matches** covers only the devices the check could settle. Each answer says how many that was, and when.

Check the vendor's advisory before you plan an upgrade. The range NVD publishes doesn't always say which release has the fix.

## Turn checks off

Remove `MCP_VULNERABILITY_CHECKS` and restart. The results stay in the folder, unused, until you delete its `cache/advisories` folder.
