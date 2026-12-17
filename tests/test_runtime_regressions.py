import asyncio,json,time,unittest
from server import server
class Runtime(unittest.IsolatedAsyncioTestCase):
 async def test_interval_and_duplicates(self):
  server.nodes.clear();server.screens.clear();writers=[]
  tcp=await asyncio.start_server(server.handle_agent,'127.0.0.1',0)
  async def connect(data):
   r,w=await asyncio.open_connection('127.0.0.1',tcp.sockets[0].getsockname()[1]);writers.append(w)
   w.write((json.dumps(data)+'\n').encode());await w.drain();return r,w
  msg=dict(name='Regression',token=server.AGENT_TOKEN,cpu=10,ram=20)
  try:
   r,w=await connect(msg);self.assertEqual(json.loads(await r.readline())['interval'],5)
   server.nodes['Regression']['interval']=30
   w.write((json.dumps(msg)+'\n').encode());await w.drain()
   self.assertEqual(json.loads(await r.readline())['interval'],30)
   self.assertEqual(server.nodes['Regression']['timeout'],65)
   owner=server.nodes['Regression']['conn']
   dr,dw=await connect(dict(msg,cpu=99));self.assertEqual(await dr.read(),b'')
   self.assertEqual(server.nodes['Regression']['conn'],owner);self.assertEqual(server.nodes['Regression']['cpu'],10)
   hello=dict(type='screen',name='Regression',token=server.AGENT_TOKEN)
   sr,sw=await connect(hello);await asyncio.sleep(.03);channel=server.screens['Regression']
   sr2,sw2=await connect(hello);self.assertEqual(await sr2.read(),b'')
   self.assertIs(server.screens['Regression'],channel);self.assertFalse(channel['writer'].is_closing())
  finally:
   for w in writers:w.close()
   await asyncio.gather(*(w.wait_closed() for w in writers))
   tcp.close();await tcp.wait_closed();await asyncio.sleep(.02)
 async def test_all_rate_limits(self):
  server.nodes.clear()
  tcp=await asyncio.start_server(server.handle_agent,'127.0.0.1',0)
  r,w=await asyncio.open_connection('127.0.0.1',tcp.sockets[0].getsockname()[1])
  async def send(cpu):
   w.write((json.dumps(dict(name='Rate',token=server.AGENT_TOKEN,cpu=cpu,ram=1))+'\n').encode());await w.drain();return json.loads(await r.readline())
  try:
   await send(1)
   for interval in (2,5,10,30):
    node=server.nodes['Rate'];node['interval']=interval
    node['last_seen']=time.time()-(interval-.5)
    stamp=node['last_seen'];old=node['cpu']
    self.assertEqual((await send(99))['interval'],interval)
    self.assertEqual(node['last_seen'],stamp);self.assertEqual(node['cpu'],old)
    node['last_seen']=time.time()-interval-.01
    await send(interval)
    self.assertEqual(node['cpu'],interval)
    self.assertEqual(node['timeout'],interval*2+5)
  finally:
   w.close();await w.wait_closed();tcp.close();await tcp.wait_closed();await asyncio.sleep(.02)
if __name__=='__main__':unittest.main()
