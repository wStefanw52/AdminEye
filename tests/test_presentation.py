import asyncio
import base64
import json
import time
import unittest
from server import server


class PresentationTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        server.nodes.clear()
        server.sessions['test'] = time.time() + 60
        server.nodes['PC'] = dict(cpu=0, ram=0, interval=5, online=True,
                                  last_seen=time.time(), presentation=True)
        self.web = await asyncio.start_server(server.handle_http, '127.0.0.1', 0)
        self.port = self.web.sockets[0].getsockname()[1]

    async def asyncTearDown(self):
        self.web.close()
        await self.web.wait_closed()
        server.nodes.clear()
        server.sessions.clear()

    async def post(self, data, authenticated=True):
        reader, writer = await asyncio.open_connection('127.0.0.1', self.port)
        body = json.dumps(data).encode()
        cookie = 'Cookie: session=test\r\n' if authenticated else ''
        writer.write((f'POST /api/presentation?name=PC HTTP/1.1\r\n{cookie}Content-Length: {len(body)}\r\n\r\n').encode() + body)
        await writer.drain()
        response = await reader.read()
        writer.close()
        await writer.wait_closed()
        return response.split(b'\r\n')[0]

    async def test_auth_and_validation(self):
        self.assertIn(b'401', await self.post(dict(type='url', url='https://example.com'), False))
        for url in ['file:///C:/test', 'javascript:alert(1)', 'https://user:pw@example.com', 'https://example.com/ bad']:
            self.assertIn(b'400', await self.post(dict(type='url', url=url)))
        self.assertFalse(server.nodes['PC'].get('presentations'))

    async def test_repeated_clicks_are_queued(self):
        for _ in range(3):
            self.assertIn(b'200', await self.post(dict(type='url', url='https://example.com')))
        self.assertEqual(len(server.nodes['PC']['presentations']), 3)

    async def test_photo_and_offline(self):
        self.assertIn(b'400', await self.post(dict(type='photo', image=base64.b64encode(b'not image').decode())))
        server.nodes['PC']['online'] = False
        self.assertIn(b'409', await self.post(dict(type='url', url='https://example.com')))


if __name__ == '__main__':
    unittest.main()
