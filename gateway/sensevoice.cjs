const { OfflineRecognizer } = require("sherpa-onnx-node");
const path = require("node:path");
const readline = require("node:readline");

const directory = process.argv[2];
const recognizer = new OfflineRecognizer({
  featConfig: { sampleRate: 16000, featureDim: 80 },
  modelConfig: {
    senseVoice: {
      model: path.join(directory, "model.int8.onnx"),
      language: "",
      useInverseTextNormalization: 1,
    },
    tokens: path.join(directory, "tokens.txt"),
    numThreads: 2,
    provider: "cpu",
  },
  decodingMethod: "greedy_search",
});

const packets = [];
readline.createInterface({ input: process.stdin }).on("line", (line) => {
  if (line) {
    packets.push(Buffer.from(line, "base64"));
    if (packets.length % 75 !== 0) return;
  }
  const data = Buffer.concat(packets);
  const pcm = new Int16Array(data.buffer, data.byteOffset, data.length / 2);
  const stream = recognizer.createStream();
  stream.acceptWaveform({ samples: Float32Array.from(pcm, sample => sample / 32768), sampleRate: 16000 });
  recognizer.decode(stream);
  const text = recognizer.getResult(stream).text.trim();
  console.log(JSON.stringify({ text, final: !line }));
  stream.free?.();
  if (!line) packets.length = 0;
});
