#!/usr/bin/env node
// Answers every line of stdin with one line of JSON. It ends with its stdin, or with "ignore-stdin"
// only when somebody ends it, at the latest after a minute.
const answers = require('node:readline').createInterface({ input: process.stdin });
answers.on('line', (line) => process.stdout.write(
  `${JSON.stringify({ process: process.pid, arguments: process.argv.slice(2), received: line })}\n`));
if (process.argv[2] === 'ignore-stdin') setTimeout(() => {}, 60_000);
