# frozen_string_literal: true

require "tmpdir"
require_relative "../../scripts/publish-docs"

Dir.mktmpdir do |dir|
  Dir.chdir(dir) do
    FileUtils.mkdir_p("published/swift/latest")
    Documentation::REQUIRED.each do |name|
      FileUtils.mkdir_p(File.dirname("site/#{name}"))
      File.write("site/#{name}", "fixture")
    end
    publish = lambda do |tag|
      File.write("site/index.html", tag)
      Documentation.stage(tag, "site", "published")
      raise "Wrong version" unless File.read("published/net/#{tag}/index.html") == tag
    end
    publish.call("0.1.0-preview.2")
    raise "Preview became latest" if File.exist?("published/net/latest")
    publish.call("0.9.0")
    publish.call("0.10.0")
    File.write("published/net/latest/stale.html", "old")
    publish.call("0.10.0")
    raise "Stale page" if File.exist?("published/net/latest/stale.html")
    publish.call("0.8.0")
    publish.call("1.0.0-preview.1")
    ["../swift", "latest", "0.10.0"].each do |tag|
      File.delete("site/api/toc.json") if tag == "0.10.0"
      begin
        Documentation.stage(tag, "site", "published")
      rescue RuntimeError => error
        raise unless error.message.match?(/Invalid documentation tag|Missing DocFX output/)
        next
      end
      raise "Accepted invalid tag or incomplete generation"
    end
    raise "Latest changed" unless File.read("published/net/latest/index.html") == "0.10.0"
    raise "Other SDK modified" unless Dir.exist?("published/swift/latest")
  end
end
puts "PASS: versioned docs, stable latest, retries, isolation and invalid input"
