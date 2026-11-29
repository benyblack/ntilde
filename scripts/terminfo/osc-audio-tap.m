#import <CoreAudio/AudioHardware.h>
#import <CoreAudio/AudioHardwareTapping.h>
#import <CoreAudio/CATapDescription.h>
#import <Foundation/Foundation.h>
#import <mach/mach_time.h>
#import <stdatomic.h>
#import <stdio.h>
#import <unistd.h>

enum { capacity = 16384 };
typedef struct {
    double hostMs, sampleTime;
    UInt32 frames;
    float peak;
} Reading;

static Reading readings[capacity];
static _Atomic bool routeChanged;

static OSStatus readProperty(AudioObjectID object, AudioObjectPropertySelector selector,
                             AudioObjectPropertyScope scope, void *data, UInt32 size) {
    AudioObjectPropertyAddress address = {selector, scope, kAudioObjectPropertyElementMain};
    return AudioObjectGetPropertyData(object, &address, 0, NULL, &size, data);
}

static AudioObjectID defaultDevice(AudioObjectPropertySelector selector) {
    AudioObjectID device = kAudioObjectUnknown;
    readProperty(kAudioObjectSystemObject, selector, kAudioObjectPropertyScopeGlobal, &device, sizeof(device));
    return device;
}

static OSStatus changed(AudioObjectID object, UInt32 count, const AudioObjectPropertyAddress *addresses, void *context) {
    atomic_store(&routeChanged, true);
    return noErr;
}

static BOOL printJson(NSDictionary *value) {
    NSData *data = [NSJSONSerialization dataWithJSONObject:value options:0 error:nil];
    return data && fwrite(data.bytes, 1, data.length, stdout) == data.length && putchar('\n') != EOF && fflush(stdout) == 0;
}

// CoreAudio reports mach_absolute_time. Node hrtime uses the continuous
// clock on Darwin. Bridge the sleep offset and check it again at shutdown.
static double clockOffset(double ticksToMs) {
    uint64_t absolute = mach_absolute_time();
    return (mach_continuous_time() - absolute) * ticksToMs;
}

static int capture(void) {
    AudioObjectID output = defaultDevice(kAudioHardwarePropertyDefaultOutputDevice);
    AudioObjectID systemOutput = defaultDevice(kAudioHardwarePropertyDefaultSystemOutputDevice);
    AudioObjectPropertyAddress streams = {kAudioDevicePropertyStreams, kAudioDevicePropertyScopeOutput, kAudioObjectPropertyElementMain};
    AudioObjectPropertyAddress route = {kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain};
    AudioObjectPropertyAddress systemRoute = {kAudioHardwarePropertyDefaultSystemOutputDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain};
    UInt32 streamSize = 0, transport = 0;
    CFStringRef uidValue = NULL;
    if (output == kAudioObjectUnknown || systemOutput != output
        || AudioObjectGetPropertyDataSize(output, &streams, 0, NULL, &streamSize) != noErr
        || streamSize != sizeof(AudioStreamID)
        || readProperty(output, kAudioDevicePropertyTransportType, kAudioObjectPropertyScopeGlobal, &transport, sizeof(transport)) != noErr
        || readProperty(output, kAudioDevicePropertyDeviceUID, kAudioObjectPropertyScopeGlobal, &uidValue, sizeof(uidValue)) != noErr
        || !uidValue) {
        fprintf(stderr, "No single-stream default and system output device\n");
        return 2;
    }
    NSString *uid = CFBridgingRelease(uidValue);

    CATapDescription *description = [[CATapDescription alloc] initExcludingProcesses:@[] andDeviceUID:uid withStream:0];
    description.name = @"Ntilde OSC 440 QA";
    description.privateTap = YES;
    description.muteBehavior = CATapUnmuted;

    __block size_t count = 0;
    __block BOOL invalid = NO;
    AudioStreamBasicDescription format = {0};
    mach_timebase_info_data_t clock;
    mach_timebase_info(&clock);
    double ticksToMs = (double)clock.numer / (double)clock.denom / 1e6;
    double offset = clockOffset(ticksToMs);
    AudioObjectID tap = kAudioObjectUnknown, aggregate = kAudioObjectUnknown;
    AudioDeviceIOProcID io = NULL;
    BOOL watchingDefault = NO, watchingSystem = NO, started = NO;
    int result = 2;
    OSStatus status;
    const char *stage;
#define CHECK(call) do { stage = #call; status = (call); if (status != noErr) goto cleanup; } while (0)

    CHECK(AudioObjectAddPropertyListener(kAudioObjectSystemObject, &route, changed, NULL));
    watchingDefault = YES;
    CHECK(AudioObjectAddPropertyListener(kAudioObjectSystemObject, &systemRoute, changed, NULL));
    watchingSystem = YES;
    CHECK(AudioHardwareCreateProcessTap(description, &tap));
    CHECK(readProperty(tap, kAudioTapPropertyFormat, kAudioObjectPropertyScopeGlobal, &format, sizeof(format)));
    if (format.mFormatID != kAudioFormatLinearPCM || !(format.mFormatFlags & kAudioFormatFlagIsFloat)
        || format.mBitsPerChannel != 32 || format.mChannelsPerFrame == 0 || format.mSampleRate < 8000) {
        stage = "unsupported tap format";
        status = -1;
        goto cleanup;
    }
    CHECK(AudioHardwareCreateAggregateDevice((__bridge CFDictionaryRef)@{
        @kAudioAggregateDeviceNameKey: @"Ntilde OSC 440 QA",
        @kAudioAggregateDeviceUIDKey: NSUUID.UUID.UUIDString,
        @kAudioAggregateDeviceIsPrivateKey: @YES,
        @kAudioAggregateDeviceTapAutoStartKey: @YES,
        @kAudioAggregateDeviceTapListKey: @[@{
            @kAudioSubTapUIDKey: description.UUID.UUIDString,
            @kAudioSubTapDriftCompensationKey: @YES
        }]
    }, &aggregate));
    CHECK(AudioDeviceCreateIOProcIDWithBlock(&io, aggregate, NULL,
        ^(const AudioTimeStamp *now, const AudioBufferList *input, const AudioTimeStamp *inputTime,
          AudioBufferList *out, const AudioTimeStamp *outputTime) {
        if (count >= capacity || !input || !input->mNumberBuffers
            || (inputTime->mFlags & (kAudioTimeStampHostTimeValid | kAudioTimeStampSampleTimeValid))
                != (kAudioTimeStampHostTimeValid | kAudioTimeStampSampleTimeValid)) {
            invalid = YES;
            return;
        }
        float peak = 0;
        UInt32 frames = 0, channels = 0;
        for (UInt32 b = 0; b < input->mNumberBuffers; b++) {
            AudioBuffer buffer = input->mBuffers[b];
            if (!buffer.mNumberChannels || !buffer.mData || !buffer.mDataByteSize
                || buffer.mDataByteSize % (sizeof(float) * buffer.mNumberChannels)) {
                invalid = YES;
                return;
            }
            UInt32 length = buffer.mDataByteSize / sizeof(float);
            UInt32 bufferFrames = length / buffer.mNumberChannels;
            if (b && frames != bufferFrames) {
                invalid = YES;
                return;
            }
            frames = bufferFrames;
            channels += buffer.mNumberChannels;
            const float *samples = buffer.mData;
            for (UInt32 i = 0; i < length; i++) {
                if (!isfinite(samples[i])) {
                    invalid = YES;
                    return;
                }
                peak = fmaxf(peak, fabsf(samples[i]));
            }
        }
        if (channels != format.mChannelsPerFrame) {
            invalid = YES;
            return;
        }
        readings[count++] = (Reading){inputTime->mHostTime * ticksToMs, inputTime->mSampleTime, frames, peak};
    }));
    CHECK(AudioDeviceStart(aggregate, io));
    started = YES;
    if (!printJson(@{@"type": @"ready", @"output": @(output), @"systemOutput": @(systemOutput), @"clockOffsetMs": @(offset),
                    @"transport": @(transport), @"stream": @0, @"channels": @(format.mChannelsPerFrame),
                    @"sampleRate": @(format.mSampleRate), @"excludedProcesses": description.processes,
                    @"exclusive": @(description.isExclusive), @"muted": @((BOOL)(description.muteBehavior != CATapUnmuted))})) {
        stage = "write readiness";
        status = -1;
        goto cleanup;
    }
    // An explicit stop or pipe closure always retires the temporary objects.
    getchar();
    stage = NULL;
    result = 0;

cleanup:
    if (stage) fprintf(stderr, "%s: %d\n", stage, (int)status);
    if (started && AudioDeviceStop(aggregate, io) != noErr) result = 2;
    if (io && AudioDeviceDestroyIOProcID(aggregate, io) != noErr) result = 2;
    if (aggregate && AudioHardwareDestroyAggregateDevice(aggregate) != noErr) result = 2;
    if (tap && AudioHardwareDestroyProcessTap(tap) != noErr) result = 2;
    if (watchingDefault && AudioObjectRemovePropertyListener(kAudioObjectSystemObject, &route, changed, NULL) != noErr) result = 2;
    if (watchingSystem && AudioObjectRemovePropertyListener(kAudioObjectSystemObject, &systemRoute, changed, NULL) != noErr) result = 2;
    if (result) return result;

    NSMutableArray *frames = [NSMutableArray arrayWithCapacity:count];
    for (size_t i = 0; i < count; i++) {
        Reading reading = readings[i];
        [frames addObject:@[@(reading.hostMs), @(reading.sampleTime), @(reading.frames), @(reading.peak)]];
    }
    return printJson(@{@"type": @"finished", @"invalid": @(invalid), @"routeChanged": @(atomic_load(&routeChanged)),
        @"clockOffsetMs": @(clockOffset(ticksToMs)),
        @"output": @(defaultDevice(kAudioHardwarePropertyDefaultOutputDevice)),
        @"systemOutput": @(defaultDevice(kAudioHardwarePropertyDefaultSystemOutputDevice)), @"frames": frames}) ? 0 : 2;
#undef CHECK
}

int main(int argc, const char **argv) {
    @autoreleasepool {
        // Fail closed even if a crashed Node owner leaves its pipe open.
        alarm(40);
        return capture();
    }
}
