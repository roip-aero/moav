Implemented all four T-08 review fixes with regression tests.

- Release ambiguous subscriptions without disconnecting.
- Reserve subscription IDs until queued events drain or the connection epoch ends.
- Reject undefined overflow policies and prevent silent batch loss.
- Isolate HTTP content-type headers per request.

**Verification**

| Check | Result |
|---|---|
| Release builds, both projects | Passed, 0 warnings |
| Test run 1 | 123/123 passed |
| Test run 2 | 123/123 passed |
| Test run 3 | 123/123 passed |
| Formatting, both projects | Passed |

Six files changed, all within the authorized SDK and test directories. No commits made.