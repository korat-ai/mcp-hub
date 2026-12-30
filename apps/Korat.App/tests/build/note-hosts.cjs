// Loaded into a build by source-maps.mjs. Writes down every other computer that the build looks for.
const dns = require('node:dns');
const fs = require('node:fs');
const net = require('node:net');

const here = new Set(['127.0.0.1', '::1', 'localhost']);
const note = (host) => {
  if (host && !here.has(host)) fs.appendFileSync(process.env.HOSTS_FILE, `${host}\n`);
};
for (const from of [dns, dns.promises]) {
  const lookup = from.lookup;
  from.lookup = function (host, ...rest) {
    note(host);
    return lookup.call(this, host, ...rest);
  };
}
const connect = net.Socket.prototype.connect;
net.Socket.prototype.connect = function (...given) {
  note((Array.isArray(given[0]) ? given[0][0] : given[0])?.host);
  return connect.apply(this, given);
};
