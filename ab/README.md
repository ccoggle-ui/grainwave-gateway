# Dispatcharr baseline sampler

Install from this repository on the Dispatcharr host as `<your-user>`:

```sh
sudo mkdir -p /opt/grainwave-gateway/ab
sudo chown <your-user>:<your-user> /opt/grainwave-gateway/ab
sudo install -m 755 gateway/ab/sample.sh /opt/grainwave-gateway/ab/sample.sh
chmod 755 /opt/grainwave-gateway/ab/sample.sh
crontab -e
```

Add this line without removing existing entries:

```cron
*/5 * * * * /opt/grainwave-gateway/ab/sample.sh
```

The host needs `python3`, `docker`, and permission for `<your-user>` to run
`docker exec` and `docker logs`. The script reads the gateway admin key
directly, or through `sudo -n cat` if direct reading fails; a missing or
unreadable key produces `nokey` rather than an error. Check that the deployed
Dispatcharr accepts this key on the stats route before relying on the samples.

Each headerless row is `timestamp_utc,new_client_behind_seconds,status,active_channels,total_clients,log_events`.
`status` is `ok`, `nokey`, or `error` for the stats request; unavailable
measurements are empty, not zero. Rows contain aggregate counts only. The
settings read is a database query; the API request is a read-only GET.

For comparable complete five-minute samples, calculate:

```text
events per active stream-hour = sum(log events) / (sum over samples of total_clients * 5/60)
```

Exclude and report intervals with missing counts or log events rather than
treating them as zero. A zero denominator has no defined rate. This count is
an approximate exposure measure, not proof that every log event is a stall.
