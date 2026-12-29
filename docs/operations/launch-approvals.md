# Approvals of launch commands

An owner approves a server together with the command that starts it. When the command or its
arguments change, the approval stops counting and the next connection creates a new request.

The Hub stores the declared arguments as one text. An argument that is empty or holds a space
or a quote is written in quotes, so `["my server"]` and `["my", "server"]` need separate
approvals.

## After the update

Earlier versions joined the arguments with a space and lost where each one began. Most
approvals stay valid. These servers ask their owner for one new approval:

| Server | What the owner sees |
|---|---|
| An argument is empty or holds a space or a quote | The change, with the old and the new text |
| The same, but the new text happens to equal the old one | A new request with `reapprovalReason: "older_hub_approval"` |
| Approved before the Hub kept definitions with approvals | The change if one was recorded, otherwise the same reason. This was already asked for before this update |

`reapprovalReason` is part of a request in `GET /api/access-requests`,
`GET /api/access-requests/{id}` and `GET /api/space`. It never contains the command, and it is
`null` when the request shows a change: the owner reads one reason, not two.

No migration is needed. Older publishers keep working.

### What an old approval cannot tell

An earlier Hub wrote `["a b"]` and `["a", "b"]` as the same text `a b`, and the database does
not say which one was declared. Such an approval stays valid for `["a", "b"]`, which is how the
text reads, even if the server was declared as `["a b"]` when it was approved.

To close this for a server that matters to you, revoke its permissions after the update and
approve the next request.

## Release note

Put this into the notes of the first release with this change:

> An approval of a server now covers its exact list of arguments. Servers with an empty
> argument, or with a space or a quote inside an argument, ask their owner for one new approval
> after the update. All other approvals stay valid.
