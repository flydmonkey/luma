#pragma once

#include "obs_session.h"

#include <obs.h>
#include <vector>

bool EncoderRegistered(const char* id);
std::string EncoderUnavailableReason(const char* id);
std::vector<const char*> EncoderCandidates(bool hardware, std::string* hardwareFailure = nullptr);
obs_encoder_t* CreateVideoEncoderById(const char* id, const StartRequest& request);
obs_encoder_t* CreateAacEncoder(size_t track);
void ProbeEncoders(const StartRequest& request, SessionStatus& result);
