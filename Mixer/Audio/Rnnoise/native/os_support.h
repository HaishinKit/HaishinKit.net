#ifndef HAISHINKIT_RNNOISE_OS_SUPPORT_H
#define HAISHINKIT_RNNOISE_OS_SUPPORT_H

// RNNoise v0.2 references this Opus header but does not ship it.
#include "common.h"
#define OPUS_CLEAR(dst, count) RNN_CLEAR(dst, count)

#endif
