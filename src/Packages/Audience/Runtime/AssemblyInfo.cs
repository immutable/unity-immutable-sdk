using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Immutable.Audience.Runtime.Tests")]
[assembly: InternalsVisibleTo("Immutable.Audience.Unity")]
[assembly: InternalsVisibleTo("Immutable.Audience.Unity.UGUI")]
[assembly: InternalsVisibleTo("Immutable.Audience.Unity.UIToolkit")]
[assembly: InternalsVisibleTo("Immutable.Audience.Unity.UGUI.Tests")]
[assembly: InternalsVisibleTo("Immutable.Audience.Unity.UIToolkit.Tests")]
[assembly: InternalsVisibleTo("Immutable.Audience.Editor")]
[assembly: InternalsVisibleTo("Immutable.Audience.Editor.Tests")]

// First-party SampleApp reaches Json.Serialize and
// JsonReader.DeserializeObject; both stay internal so their
// signatures aren't frozen into the public API.
[assembly: InternalsVisibleTo("Immutable.Audience.Samples.SampleApp")]
