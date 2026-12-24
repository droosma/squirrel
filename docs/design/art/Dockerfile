FROM ubuntu:26.04
RUN apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends blender python3-numpy python3-pil webp ffmpeg libgl1 libegl1 libgl1-mesa-dri >/dev/null 2>&1; blender --version | head -2
