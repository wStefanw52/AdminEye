import asyncio
import json
import time
import unittest
from unittest.mock import Mock
from server import server


class PauseResumeTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        server.nodes.clear()
        server.screens.clear()
        server.sessions['pause-test'] = time.time() + 60
        self.tcp = await asyncio.start_server(server.handle_agent, '127.0.0.1', 0)
        self.web = await asyncio.start_server(server.handle_http, '127.0.0.1', 0)
        self.reader, self.writer = await asyncio.open_connection('127.0.0.1', self.tcp.sockets[0].getsockname()[1])

    async def asyncTearDown(self):
        self.writer.close()
        await self.writer.wait_closed()
        self.tcp.close()
        self.web.close()
        await self.tcp.wait_closed()
        await self.web.wait_closed()
        await asyncio.sleep(.02)
        server.nodes.clear()
        server.screens.clear()
        server.sessions.pop('pause-test', None)

    async def send(self, control=False, cpu=12):
        data = dict(name='PC', token=server.AGENT_TOKEN, remote_pause=True)
        if control:
            data.update(type='control', paused=True)
        else:
            data.update(cpu=cpu, ram=20)
        self.writer.write((json.dumps(data) + '\n').encode())
        await self.writer.drain()
        return json.loads(await asyncio.wait_for(self.reader.readline(), 2))

    async def request(self, path, auth=True, method='POST'):
        r, w = await asyncio.open_connection('127.0.0.1', self.web.sockets[0].getsockname()[1])
        cookie = 'Cookie: session=pause-test\r\n' if auth else ''
        w.write((method + ' ' + path + ' HTTP/1.1\r\n' + cookie + 'Content-Length: 0\r\n\r\n').encode())
        await w.drain()
        data = await asyncio.wait_for(r.read(), 2)
        w.close()
        await w.wait_closed()
        return data.split(b'\r\n')[0]

    async def test_full_pause_and_resume(self):
        await self.send()
        node = server.nodes['PC']
        node['interval'] = 30
        self.assertIn(b'401', await self.request('/api/command?name=PC&action=pause_agent', False))
        self.assertIn(b'200', await self.request('/api/command?name=PC&action=pause_agent'))
        stamp = node['last_seen']
        history = list(node['history'])
        # Команда отправляется даже при раннем замере и повторяется до паузы.
        self.assertEqual((await self.send())['command'], 'pause_agent')
        self.assertEqual((await self.send())['command'], 'pause_agent')
        await self.send(control=True)
        await self.send(control=True)
        snapshot = server.nodes_snapshot()['nodes'][0]
        self.assertTrue(snapshot['paused'])
        self.assertTrue(snapshot['control_online'])
        self.assertFalse(snapshot['online'])
        self.assertIsNone(snapshot['pending_command'])
        self.assertEqual(node['last_seen'], stamp)
        self.assertEqual(node['history'], history)
        self.assertIn(b'400', await self.request('/api/forget?name=PC'))
        self.assertIn(b'400', await self.request('/api/command?name=PC&action=reboot'))
        # Даже при существующем канале экрана ввод и просмотр во время паузы запрещены.
        channel = dict(writer=Mock(), viewers=1, frame=b'old frame', seq=1)
        server.screens['PC'] = channel
        self.assertIn(b'400', await self.request('/api/mouse?name=PC&type=click&x=0.5&y=0.5'))
        self.assertIn(b'400', await self.request('/api/key?name=PC&key=a&code=KeyA'))
        self.assertIn(b'404', await self.request('/api/screen?name=PC', method='GET'))
        self.assertIn(b'401', await self.request('/api/command?name=PC&action=resume_agent', False))
        self.assertIn(b'200', await self.request('/api/command?name=PC&action=resume_agent'))
        self.assertEqual((await self.send(control=True))['command'], 'resume_agent')
        self.assertEqual((await self.send(control=True))['command'], 'resume_agent')
        self.assertEqual(server.nodes_snapshot()['nodes'][0]['pending_command'], 'resume_agent')
        # Возобновление принимается немедленно, хотя интервал метрик — 30 с.
        self.assertNotIn('command', await self.send(cpu=42))
        self.assertEqual(node['cpu'], 42)
        self.assertFalse(node['paused'])
        self.assertTrue(server.is_online(node))
        self.assertEqual(node['interval'], 30)
        self.assertIsNone(server.nodes_snapshot()['nodes'][0]['pending_command'])

    async def test_pause_recovers_after_server_state_reset(self):
        await self.send(control=True)
        snapshot = server.nodes_snapshot()['nodes'][0]
        self.assertIsNone(snapshot['cpu'])
        self.assertTrue(snapshot['control_online'])
        self.assertIn(b'200', await self.request('/api/command?name=PC&action=resume_agent'))
        self.assertEqual((await self.send(control=True))['command'], 'resume_agent')
        await self.send(cpu=23)
        self.assertTrue(server.is_online(server.nodes['PC']))

    async def test_disconnected_control_can_queue_resume(self):
        await self.send(control=True)
        self.writer.close()
        await self.writer.wait_closed()
        await asyncio.sleep(.02)
        self.assertFalse(server.control_online(server.nodes['PC']))
        self.assertIn(b'401', await self.request('/api/command?name=PC&action=resume_agent', False))
        self.assertIn(b'200', await self.request('/api/command?name=PC&action=resume_agent'))
        self.assertEqual(server.nodes_snapshot()['nodes'][0]['pending_command'], 'resume_agent')
        self.reader, self.writer = await asyncio.open_connection('127.0.0.1', self.tcp.sockets[0].getsockname()[1])
        self.assertEqual((await self.send(control=True))['command'], 'resume_agent')
        self.assertNotIn('command', await self.send(cpu=23))
        self.assertTrue(server.is_online(server.nodes['PC']))
