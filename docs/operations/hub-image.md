# The Hub image: user, keys and file system

The image runs the Hub as the ordinary user **1654**, not as root. This page says what that
user must be able to read and write, and how to move a Hub that ran an earlier image.

| What | Where | Access |
|---|---|---|
| Signing key | The file in `OpenIddict__SigningKeyPath`, or none when `OpenIddict__SigningKeyBase64` holds the key | Read |
| Data Protection keys | The folder in `Korat__DataProtectionKeyPath`, or PostgreSQL when `KORAT_ADVERTISED_IP` is set | Read and write |
| Temporary files | `/tmp` | Read and write |

Nothing else is written, so the root file system can be read-only. The ports are 8080 (web)
and 8081 (gRPC).

Outside development the Hub does not start when

- it cannot read its signing key,
- it cannot read a Data Protection key or add a new one,
- it has no place to keep Data Protection keys.

The message names the path and the command that repairs it. The Hub never replaces keys that
it cannot read, because that would sign everybody out. On the first start with an empty
folder it creates them and logs a warning. If you see that warning on a Hub that has run
before, stop it: its volume is not mounted where it should be.

## Docker Compose

These are the parts of the service that concern the user, the keys and the file system. The
database, the address and the sign-in need their own settings.

```yaml
services:
  hub:
    image: ghcr.io/korat-ai/mcp-hub@sha256:<digest>
    read_only: true
    tmpfs: [/tmp]
    cap_drop: [ALL]
    security_opt: ["no-new-privileges:true"]
    environment:
      OpenIddict__SigningKeyPath: /data/signing.pfx
      Korat__DataProtectionKeyPath: /data/keys
    volumes:
      - hub_data:/data

volumes:
  hub_data:
```

A new named volume mounted at `/data` belongs to the right user from the start. A folder of
the host does not: run `sudo chown -R 1654:1654 <folder>` once.

### Move from an image that ran as root

The earlier image created the keys as root, and only root can read them. Give them to the
new user once, while the Hub is stopped:

```sh
docker compose stop hub
docker compose run --rm --no-deps --user root --cap-add CHOWN --cap-add DAC_READ_SEARCH \
  --entrypoint chown hub -R 1654:1654 /data
docker compose up -d hub
```

To go back, start the earlier image. It runs as root and can still read the keys.

If `Korat__DataProtectionKeyPath` was not set, the earlier image kept the keys in
`/root/.aspnet/DataProtection-Keys` inside the container. They are lost when the container is
removed. If people should stay signed in, copy them before you change the service:

```sh
docker compose cp hub:/root/.aspnet/DataProtection-Keys ./old-keys
```

After you have changed the service, put them on the volume and run the `chown` above. Delete
the copy when the Hub is up.

```sh
docker compose run --rm --no-deps --user root --cap-add DAC_OVERRIDE -v ./old-keys:/old-keys:ro \
  --entrypoint sh hub -c 'mkdir -p /data/keys && cp /old-keys/*.xml /data/keys/'
```

## Kubernetes

```yaml
spec:
  securityContext:
    runAsNonRoot: true
    runAsUser: 1654
    runAsGroup: 1654
    fsGroup: 1654
    fsGroupChangePolicy: OnRootMismatch
    seccompProfile:
      type: RuntimeDefault
  containers:
    - name: hub
      securityContext:
        allowPrivilegeEscalation: false
        readOnlyRootFilesystem: true
        capabilities:
          drop: [ALL]
      volumeMounts:
        - name: tmp
          mountPath: /tmp
  volumes:
    - name: tmp
      emptyDir: {}
```

Hubs that share a database (`KORAT_ADVERTISED_IP`) keep their Data Protection keys in
PostgreSQL and need no volume for them.

### Move from an image that ran as root

`fsGroup` is the upgrade step. When the pod starts, Kubernetes gives the files on its volumes
to group 1654 and lets the group read and write them. This also covers a signing key that is
mounted from a Secret.

Some volume types ignore `fsGroup`, for example `hostPath` and many NFS drivers. The Hub then
stops with the message above. Add an init container for one rollout. It runs as root, so the
namespace must allow that:

```yaml
initContainers:
  - name: own-keys
    image: ghcr.io/korat-ai/mcp-hub@sha256:<digest>
    command: [chown, -R, "1654:1654", /data]
    securityContext:
      runAsUser: 0
      runAsNonRoot: false
    volumeMounts:
      - name: hub-data
        mountPath: /data
```

## Several Hubs that share a database

They call each other and read each other's messages. The release that ends the sessions of a
replaced publisher connection ([#445](https://github.com/korat-ai/mcp-hub/issues/445)) changes
these calls, so it cannot run beside an earlier one:

1. Stop all Hubs of the earlier version and wait until they have ended. Connected programs lose
   their connection, and a request that is under way ends with an error.
2. Start the Hubs of the new version. The programs connect again by themselves.

Do the same to go back. On Kubernetes, set `strategy: { type: Recreate }` for this rollout,
because the default one runs both versions side by side.

## Release note

Put this into the notes of the first release with this image:

> The Hub image now runs as user 1654 instead of root. If your Hub keeps its signing key or
> Data Protection keys on a volume, change the owner of that volume before you start the new
> image. Otherwise the Hub does not start and says which path it cannot use. Outside
> development a single Hub now also needs `Korat__DataProtectionKeyPath`. Steps:
> docs/operations/hub-image.md.
>
> Several Hubs that share a database cannot run this version beside an earlier one. Stop all of
> them before you start the new version, and also before you go back.
