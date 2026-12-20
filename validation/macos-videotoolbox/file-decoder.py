import ctypes as c,subprocess,hashlib,sys,json
lib=c.CDLL(sys.argv[1])
lib.hk_vt_file_create.restype=c.c_void_p
lib.hk_vt_file_push.argtypes=[c.c_void_p,c.c_char_p,c.c_int,c.c_int64,c.c_int64]
lib.hk_vt_file_drain.argtypes=[c.c_void_p]
lib.hk_vt_file_read.argtypes=[c.c_void_p,c.c_void_p,c.c_int,c.POINTER(c.c_int),c.POINTER(c.c_int),c.POINTER(c.c_int64)]
lib.hk_vt_file_free.argtypes=[c.c_void_p]
video=sys.argv[2]
stream=subprocess.check_output(['ffmpeg','-v','error','-i',video,'-c','copy','-bsf:v','h264_mp4toannexb,h264_metadata=aud=insert','-f','h264','-'])
units=stream.split(b'\x00\x00\x00\x01\x09')
packets=json.loads(subprocess.check_output(['ffprobe','-v','error','-select_streams','v','-show_packets','-show_entries','packet=pts_time,dts_time','-of','json',video]))['packets']
assert len(packets)==len(units)-1==45
expected=sorted(round(float(packet['pts_time'])*10000000) for packet in packets)
lib.hk_vt_file_reset.argtypes=[c.c_void_p]
p=lib.hk_vt_file_create();hashes=[];times=[]
def read():
 while True:
  w,h,t=c.c_int(),c.c_int(),c.c_int64()
  n=lib.hk_vt_file_read(p,None,0,c.byref(w),c.byref(h),c.byref(t))
  assert n>=0
  if n==0: break
  buf=c.create_string_buffer(n)
  assert lib.hk_vt_file_read(p,buf,n,c.byref(w),c.byref(h),c.byref(t))==n
  assert (w.value,h.value)==(320,240)
  hashes.append(hashlib.sha256(buf.raw).hexdigest())
  times.append(t.value)
try:
 for run in range(2):
  hashes.clear();times.clear()
  for i,(data,packet) in enumerate(zip(units[1:],packets)):
   unit=b'\0\0\0\1\x09'+data
   pts=round(float(packet['pts_time'])*10000000)
   dts=round(float(packet['dts_time'])*10000000)
   result=lib.hk_vt_file_push(p,unit,len(unit),pts,dts)
   assert result==0, (i,result)
   read()
  assert lib.hk_vt_file_drain(p)==0
  read()
  assert len(hashes)==45 and len(set(hashes))>30,len(hashes)
  assert times==expected, ('Incorrect presentation order',times)
  assert lib.hk_vt_file_reset(p)==0
 print('PASS native VideoToolbox: H.264 B-frame fixture,45 frames in real PTS order,changing pixels,drain and reset/replay.')
finally: lib.hk_vt_file_free(p)
