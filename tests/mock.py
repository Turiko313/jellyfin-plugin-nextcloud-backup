"""Faux serveur Nextcloud, uniquement pour le réseau de test interne."""
import ssl, json, io, zipfile
from http.server import BaseHTTPRequestHandler, HTTPServer

parts = []
files = {}
manual = [f"jellyfin-backup-2020010{i}000000.zip" for i in range(1,5)]
bogus = 'jellyfin-backup-20220101000000.zip'
class Handler(BaseHTTPRequestHandler):
    def answer(self, code, body=b''):
        if isinstance(body,dict):
            body=json.dumps(body).encode()
        self.send_response(code)
        self.send_header('Content-Length', str(len(body)))
        self.send_header('ETag', '"v1"')
        self.end_headers()
        if body: self.wfile.write(body)
    def do_POST(self):
        if self.path.endswith('/poll'):
            self.answer(200,dict(loginName="demo",appPassword="synthetic-access"))
        else:
            self.answer(200,dict(login="https://cloudtest/accept",poll=dict(token="fake")))
    def do_PROPFIND(self):
        assert self.headers.get("Authorization")
        if self.headers.get('Depth') == '1':
            def row(name,props):
                return f'<d:response><d:href>{self.path}{name}</d:href><d:propstat><d:prop>{props}</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>'
            xml='<d:multistatus xmlns:d="DAV:" xmlns:o="http://owncloud.org/ns">'
            xml+=row('','<o:fileid>42</o:fileid><d:resourcetype><d:collection/></d:resourcetype>')
            xml+=''.join(row(n,'<d:getetag>"v1"</d:getetag><d:resourcetype/>') for n in files)
            self.answer(207,(xml+'</d:multistatus>').encode())
            return
        self.answer(207,b'<d:multistatus xmlns:d="DAV:" xmlns:o="http://owncloud.org/ns"><d:response><d:propstat><d:prop><o:fileid>42</o:fileid><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response></d:multistatus>')
    def do_HEAD(self):
        self.answer(200 if self.path.split('/')[-1] in files else 404)
    def do_MKCOL(self):
        assert self.headers["Destination"].startswith("https://cloudtest/remote.php/dav/files/demo/test/")
        parts.clear()
        self.answer(201)
    def do_PUT(self):
        assert self.headers["Destination"]
        parts.append(self.rfile.read(int(self.headers['Content-Length'])))
        self.answer(201)
    def do_MOVE(self):
        name=self.headers['Destination'].split('/')[-1]
        assert self.headers["Overwrite"]=="F" and name not in files
        payload=b''.join(parts)
        assert len(payload)==int(self.headers['OC-Total-Length'])
        with zipfile.ZipFile(io.BytesIO(payload)) as z:
            assert z.testzip() is None
            assert not any(b'synthetic-access' in z.read(n) for n in z.namelist())
        files[name]=payload
        for n in manual: files[n]=payload
        files[bogus]=b'not a Jellyfin archive'
        files['unrelated.zip']=b'test'
        self.answer(201)
    def do_GET(self):
        if self.path=='/check':
            self.answer(200,dict(remaining=sorted(files)))
            return
        name=self.path.split('/')[-1]
        self.answer(200,files[name]) if name in files else self.answer(404)
    def do_DELETE(self):
        name=self.path.split('/')[-1]
        assert self.headers.get('If-Match')=='"v1"'
        assert name in manual[:2]
        del files[name]
        self.answer(204)

server=HTTPServer(('0.0.0.0',443),Handler)
ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
ctx.load_cert_chain('/certs/test.crt','/certs/test.key')
server.socket=ctx.wrap_socket(server.socket,server_side=True)
server.serve_forever()
