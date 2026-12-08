import http from 'node:http';

const requestedPort = Number.parseInt(process.env.PORT ?? '0', 10);
const port = Number.isFinite(requestedPort) ? requestedPort : 0;

const server = http.createServer((req, res) => {
  if (req.url === '/health') {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ status: 'ok', service: 'dev05-health' }));
    return;
  }
  res.writeHead(200, { 'Content-Type': 'text/plain' });
  res.end('dev05-service-alive');
});

server.listen(port, '127.0.0.1', () => {
  const addr = server.address();
  const actualPort = typeof addr === 'object' && addr ? addr.port : port;
  console.log(`READY listening=http://127.0.0.1:${actualPort}`);
});

const shutdown = () => {
  server.close(() => {
    process.exit(0);
  });
};

process.on('SIGINT', shutdown);
process.on('SIGTERM', shutdown);