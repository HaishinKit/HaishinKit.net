require 'json'
require 'open3'

root = ARGV.fetch(0)
ffprobe = ENV.fetch('FFPROBE', 'ffprobe')
probe = lambda do |name|
  output, status = Open3.capture2e(ffprobe, '-v', 'error', '-show_streams', '-show_format', '-of', 'json', File.join(root, name))
  abort output unless status.success?
  JSON.parse(output)
end
av = probe.call('audio-video.mp4')
video = av.fetch('streams').find { |stream| stream['codec_type'] == 'video' }
audio = av.fetch('streams').find { |stream| stream['codec_type'] == 'audio' }
raise 'Incorrect MP4 tracks' unless video&.fetch('codec_name') == 'h264' && audio&.fetch('codec_name') == 'aac' && audio['sample_rate'] == '48000' && audio['channels'] == 2
raise 'Incorrect MP4 duration' unless (av.fetch('format').fetch('duration').to_f - 2).abs < 0.05
raise 'Video-only MP4 has an audio track' unless probe.call('video-only.mp4').fetch('streams').map { |stream| stream['codec_type'] } == ['video']
frames = File.readlines(File.join(root, 'video.md5')).reject { |line| line.start_with?('#') }
raise 'Incorrect video count/content' unless frames.length == 60 && frames.map { |line| line.split(',').last.strip }.uniq.length >= 50
pcm = File.binread(File.join(root, 'audio.s16le')).unpack('s<*')
raise 'Insufficient PCM' unless pcm.length >= 96000 * 2
2.times do |channel|
  samples = pcm.each_slice(2).map { |pair| pair[channel] / 32768.0 }.drop(4096).take(80000)
  rms = Math.sqrt(samples.sum { |value| value * value } / samples.length)
  frequency = channel.zero? ? 440 : 880
  real = imaginary = 0.0
  samples.each_with_index do |value, index|
    angle = 2 * Math::PI * frequency * index / 48000
    real += value * Math.cos(angle); imaginary += value * Math.sin(angle)
  end
  tone = Math.sqrt(real * real + imaginary * imaginary) * Math.sqrt(2) / samples.length / rms
  raise "Incorrect channel #{channel}: #{rms}, #{tone}" unless rms > 0.1 && tone > 0.98
end
puts 'PASS independent MP4: H.264/AAC, two seconds, 60 changing frames, stereo 440/880 Hz and video-only track'
