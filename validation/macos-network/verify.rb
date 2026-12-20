require 'json'

video_path, pcm_path = ARGV
abort 'Pass video.framemd5 (or --pcm) and decoded.s16le' unless pcm_path
report = { boundary: 'decoded PTS extent/PCM bytes, not physical playback or latency' }
video_ok = true
unless video_path == '--pcm'
  lines = File.readlines(video_path)
  clock = lines.find { |line| line.start_with?('#tb 0:') }&.match(/(\d+)\/(\d+)/)
  dimensions = lines.find { |line| line.start_with?('#dimensions 0:') }&.match(/(\d+)x(\d+)/)
  abort 'Missing video timebase/dimensions' unless clock && dimensions
  scale = clock[1].to_f / clock[2].to_i
  frames = lines.reject { |line| line.start_with?('#') || line.strip.empty? }.map { |line| line.split(',').map(&:strip) }
  abort 'Missing decoded video' if frames.empty?
  pts = frames.map { |frame| frame[2].to_i }
  span = (pts.last + frames.last[3].to_i - pts.first) * scale
  backsteps = pts.each_cons(2).count { |a, b| b < a }
  distinct = frames.map(&:last).uniq.length
  report.merge!(width: dimensions[1].to_i, height: dimensions[2].to_i, video_frames: frames.length,
    distinct_frames: distinct, video_seconds: span, video_pts_backsteps: backsteps)
  video_ok = span >= 20 && distinct >= 10 && backsteps.zero? && dimensions[1..2].map(&:to_i) == [1280, 720]
end
pcm = File.binread(pcm_path).unpack('s<*')
rate = 48_000
count = pcm.length / 2
abort 'Expected at least one second of stereo PCM' if count < rate
start = (count - rate) / 2
channels = [440, 880].each_with_index.map do |frequency, channel|
  energy = real = imaginary = 0.0
  rate.times do |i|
    sample = pcm[(start + i) * 2 + channel] / 32768.0
    angle = 2 * Math::PI * frequency * i / rate
    energy += sample * sample
    real += sample * Math.cos(angle)
    imaginary += sample * Math.sin(angle)
  end
  fraction = energy.zero? ? 0 : 2 * (real * real + imaginary * imaginary) / (rate * energy)
  { frequency_hz: frequency, rms: Math.sqrt(energy / rate), tone_fraction: fraction }
end
report.merge!(audio_seconds: count.to_f / rate, channels: channels)
puts JSON.pretty_generate(report)
abort 'Decoded-media check failed' unless video_ok && count.to_f / rate >= 20 &&
  channels.all? { |channel| channel[:rms] > 0.01 && channel[:tone_fraction] > 0.8 }
