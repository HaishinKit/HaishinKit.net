# frozen_string_literal: true

require "fileutils"

# Stage only the .NET subtree of a docs.haishinkit.com checkout.
module Documentation
  STABLE = /\A\d+\.\d+\.\d+\z/
  TAG = /\A\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?\z/
  REQUIRED = %w[
    index.html toc.json rtmp-client.html public/docfx.min.css api/toc.json
    api/HaishinKit.Mixer.MediaMixer.html
    api/HaishinKit.Mixer.Screens.PagScreenObject.html
    api/HaishinKit.Mixer.Screens.LottieScreenObject.html
    api/HaishinKit.Codecs.Opus.OpusEncoder.html
    api/HaishinKit.Streaming.Rtmp.RtmpConnection.html
  ].freeze

  def self.stage(version, site, checkout)
    raise "Invalid documentation tag" unless TAG.match?(version)
    REQUIRED.each do |file|
      path = File.join(site, file)
      raise "Missing DocFX output: #{file}" unless File.file?(path) && File.size?(path)
    end

    root = File.join(checkout, "net")
    raise "Refusing symlinked documentation root" if File.symlink?(root)
    FileUtils.mkdir_p(root)
    targets = [version]
    if STABLE.match?(version)
      stable = Dir.children(root).grep(STABLE) + [version]
      newest = stable.max_by { |tag| tag.split(".").map(&:to_i) }
      targets << "latest" if newest == version
    end

    targets.each do |name|
      destination = File.join(root, name)
      FileUtils.rm_r(destination) if File.exist?(destination) || File.symlink?(destination)
      FileUtils.cp_r(site, destination)
    end
  end
end

if $PROGRAM_NAME == __FILE__
  abort "Usage: ruby scripts/publish-docs.rb VERSION SITE CHECKOUT" unless ARGV.size == 3
  Documentation.stage(*ARGV)
end
