namespace AutoMp4Reporter;

readonly record struct TranscriptLine(TimeSpan Start, TimeSpan End, string Text, string Language);
