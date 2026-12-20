#!/usr/bin/env ruby
# Reject development bundles whose native dependencies need a newer OS than advertised.
require 'open3'
require 'rubygems/version'

root = File.expand_path(ARGV.fetch(0))
minimum = Gem::Version.new('27.2')
host = File.join(root, 'HaishinKit.Desktop')
architectures, status = Open3.capture2e('xcrun', 'lipo', '-archs', host)
abort "Cannot inspect app host architecture: #{architectures}" unless status.success?
native_files = Dir[File.join(root, '**', '*.dylib')] + [host]
queue = architectures.split.flat_map { |architecture| native_files.map { |path| [path, architecture] } }
visited = {}
until queue.empty?
  candidate, architecture = queue.shift
  path = File.realpath(candidate)
  key = [path, architecture]
  next if visited[key]
  visited[key] = true
  load_commands, status = Open3.capture2e('xcrun', 'otool', '-arch', architecture, '-l', path)
  abort "Cannot inspect native dependency #{path}: #{load_commands}" unless status.success?
  versions = load_commands.scan(/\bminos\s+(\d+(?:\.\d+)*)/).flatten
  versions += load_commands.scan(/cmd LC_VERSION_MIN_MACOSX\s+cmdsize \d+\s+version (\d+(?:\.\d+)*)/).flatten
  abort "Missing macOS deployment version: #{path}" if versions.empty?
  versions.each do |version|
    abort "#{path} requires macOS #{version}; this bundle supports macOS #{minimum}+. Use compatible native dependencies." if Gem::Version.new(version) > minimum
  end
  links, status = Open3.capture2e('xcrun', 'otool', '-arch', architecture, '-L', path)
  abort "Cannot inspect linked dependencies: #{path}" unless status.success?
  # A dylib's first entry is its own install name, not a dependency.
  links.lines.drop(File.extname(path) == '.dylib' ? 2 : 1).each do |line|
    dependency = line.strip.split(' (compatibility version', 2).first
    next if dependency.start_with?('/System/', '/usr/lib/')
    if dependency.start_with?('@loader_path/')
      dependency = dependency.sub('@loader_path', File.dirname(path))
    elsif dependency.start_with?('@rpath/', '@executable_path/')
      dependency = File.join(root, File.basename(dependency))
    end
    abort "Cannot resolve native dependency #{dependency} from #{path}" unless File.file?(dependency)
    queue << [dependency, architecture]
  end
end
warn "PASS native deployment targets: macOS #{minimum}+ (#{visited.length} libraries/hosts)"
