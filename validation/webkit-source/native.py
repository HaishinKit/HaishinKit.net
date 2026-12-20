"""Standalone SDK WebKit bridge test; only local synthetic pages are loaded."""
from pathlib import Path
import http.server
import subprocess
import sys
import threading
root=Path(__file__).resolve().parents[2]
out=Path(sys.argv[1]).resolve();out.mkdir(parents=True,exist_ok=False)
requests=[];forbidden=[]
class Blocked(http.server.BaseHTTPRequestHandler):
    def log_message(self,*args):pass
    def do_GET(self):forbidden.append(self.path);self.send_response(204);self.end_headers()
blocked=http.server.ThreadingHTTPServer(('127.0.0.1',0),Blocked)
class Fixture(http.server.BaseHTTPRequestHandler):
    def log_message(self,*args):pass
    def do_GET(self):
        requests.append((self.path,self.headers.get('Cookie','')))
        if self.path in ('/overlay','/overlay?navigate','/after-navigation'):
            body=("""<!doctype html><style>html,body{margin:0;background:transparent}#marker{position:absolute;top:0;left:0;width:32px;height:32px;background:red}#partial{position:absolute;left:32px;top:32px;width:32px;height:32px;background:blue;opacity:.5}#pulse{position:absolute;top:40px;left:0;width:16px;height:16px;background:red}</style><div id='marker'></div><div id='partial'></div><div id='pulse'></div><script>document.cookie='sdk=fixture; path=/; Max-Age=60';fetch('/session');fetch('http://127.0.0.1:PORT/blocked').catch(()=>{});window.open('/popup');function tick(t){document.getElementById('pulse').style.background=Math.floor(t/300)%2?'blue':'red';requestAnimationFrame(tick)}requestAnimationFrame(tick)</script>""".replace('PORT',str(blocked.server_port))).encode()
            # Exercise navigation in an isolated session after checking profile reuse.
            if self.path == '/overlay?navigate':
                body += b"<script>setTimeout(() => location.replace('/after-navigation'), 400)</script>"
            if self.path == '/after-navigation':
                # Distinguish documents even when the interval matches the animation period.
                body += b'<style>#pulse{background:purple!important}</style>'
            self.send_response(200);self.send_header('Content-Type','text/html');self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
        else:self.send_response(204);self.end_headers()
server=http.server.ThreadingHTTPServer(('127.0.0.1',0),Fixture)
for s in (server,blocked):threading.Thread(target=s.serve_forever,daemon=True).start()
try:
    subprocess.run(['xcrun','swiftc','-swift-version','5','-target','arm64-apple-macos15.5','-O',str(root/'Mixer/Screens/WebView/MacOS/BrowserCapture.swift'),str(Path(__file__).with_name('NativeValidation.swift')),'-o',str(out/'WebKitValidation')],check=True)
    subprocess.run([str(out/'WebKitValidation'),f'http://127.0.0.1:{server.server_port}/overlay'],check=True,timeout=45)
    pages=[cookie for path,cookie in requests if path=='/overlay']
    assert len(pages)==4 and not pages[0] and 'sdk=fixture' in pages[1] and not any(pages[2:]),requests
    assert sum(path=='/after-navigation' for path,_ in requests)==1,requests
    assert sum(path=='/session' and 'sdk=fixture' in cookie for path,cookie in requests)==6,requests
    assert not any(path=='/popup' for path,cookie in requests),requests
    assert not forbidden,forbidden
    print('PASS: persistent profile reuse, fresh nonpersistent cookies, same-source cookies, denied popup and cross-origin subresource')
finally:
    for s in (server,blocked):s.shutdown();s.server_close()
