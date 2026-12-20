"""Independently decode the synthetic outputs from --native; ffmpeg is test-only."""
import array,json,math,subprocess,sys
from pathlib import Path
folder=Path(sys.argv[1]).resolve();results=[]
cases=[('aac.mp4','aac'),('opus.ts','opus'),('video-only.mp4',None),('flat.mp4','aac')]
if (folder/'native.mp4').exists():cases.append(('native.mp4','aac'))
for name,codec in cases:
 path=folder/name
 streams=json.loads(subprocess.check_output(['ffprobe','-v','error','-count_frames','-show_streams','-of','json',str(path)]))['streams']
 video=next(s for s in streams if s['codec_type']=='video');audio=next((s for s in streams if s['codec_type']=='audio'),None)
 assert video['codec_name']=='h264' and (video['width'],video['height'])==(160,96) and int(video['nb_read_frames'])>=60,video
 # Keep the input time base when checking irregularly spaced video frames.
 packets=json.loads(subprocess.check_output(['ffprobe','-v','error','-select_streams','v:0','-show_entries','packet=dts','-of','json',str(path)]))['packets']
 times=[int(p['dts']) for p in packets]
 assert times and all(b>a for a,b in zip(times,times[1:])),(name,times)
 subprocess.run(['ffmpeg','-v','error','-xerror','-i',str(path),'-fps_mode','passthrough','-enc_time_base:v','demux','-f','null','-'],check=True)
 levels=[]
 if codec:
  assert audio and audio['codec_name']==codec and audio['sample_rate']=='48000' and audio['channels']==2,audio
  raw=subprocess.check_output(['ffmpeg','-v','error','-i',str(path),'-ss','0.8','-t','0.5','-ar','48000','-ac','2','-f','s16le','-'])
  pcm=array.array('h');pcm.frombytes(raw)
  if sys.byteorder!='little':pcm.byteswap()
  for channel,frequency in enumerate([440,880]):
   samples=pcm[channel::2];rms=math.sqrt(sum(x*x for x in samples)/len(samples))
   amp=2*math.hypot(sum(x*math.cos(2*math.pi*frequency*i/48000) for i,x in enumerate(samples)),sum(x*math.sin(2*math.pi*frequency*i/48000) for i,x in enumerate(samples)))/len(samples)
   assert rms>1000 and amp/(math.sqrt(2)*rms)>.8,(name,channel,rms,amp)
   levels.append(rms)
 else:assert audio is None,audio
 results.append(dict(file=name,videoFrames=int(video['nb_read_frames']),audio=codec,rms=levels))
 print('PASS:',results[-1])
(folder/'verified.json').write_text(json.dumps(results,indent=2)+'\n')
