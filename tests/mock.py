"""Faux serveur Nextcloud, uniquement pour le réseau de test interne."""
import ssl, json, io, zipfile
from http.server import BaseHTTPRequestHandler, HTTPServer

parts = []
remote = None
class Handler(BaseHTTPRequestHandler):
    def answer(self, code, body=b''):
        if isinstance(body,dict):
            body=json.dumps(body).encode()
        self.send_response(code)
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        if body: self.wfile.write(body)
    def do_POST(self):
        if self.path.endswith('/poll'):
            self.answer(200,dict(loginName="demo",appPassword="synthetic-access"))
        else:
            self.answer(200,dict(login="https://cloudtest/accept",poll=dict(token="fake")))
    def do_PROPFIND(self):
        assert self.headers.get("Authorization")
        self.answer(207,b'<d:multistatus xmlns:d="DAV:" xmlns:o="http://owncloud.org/ns"><d:response><d:propstat><d:prop><o:fileid>42</o:fileid><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response></d:multistatus>')
    def do_HEAD(self):
        self.answer(404 if remote is None else 200)
    def do_MKCOL(self):
        assert self.headers["Destination"].startswith("https://cloudtest/remote.php/dav/files/demo/test/")
        parts.clear()
        self.answer(201)
    def do_PUT(self):
        assert self.headers["Destination"]
        parts.append(self.rfile.read(int(self.headers['Content-Length'])))
        self.answer(201)
    def do_MOVE(self):
        global remote
        assert self.headers["Overwrite"]=="F" and remote is None
        payload=b''.join(parts)
        assert len(payload)==int(self.headers['OC-Total-Length'])
        with zipfile.ZipFile(io.BytesIO(payload)) as z:
            assert z.testzip() is None
            assert not any(b'synthetic-access' in z.read(n) for n in z.namelist())
        remote=payload
        self.answer(201)
    def do_GET(self):
        self.answer(200,remote) if remote else self.answer(404)

server=HTTPServer(('0.0.0.0',443),Handler)
ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
ctx.load_cert_chain('/certs/test.crt','/certs/test.key')
server.socket=ctx.wrap_socket(server.socket,server_side=True)
server.serve_forever()
