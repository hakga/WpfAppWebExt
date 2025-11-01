using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace WpfAppWebExt {
    internal static class StreamWriterHelper {
        public static async Task WriteJsonAsync(Stream stream, object obj, CancellationToken token) {
            string json = JsonSerializer.Serialize(obj);
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            byte[] lengthBytes = BitConverter.GetBytes(jsonBytes.Length);

            await stream.WriteAsync(lengthBytes, 0, 4, token);
            await stream.WriteAsync(jsonBytes, 0, jsonBytes.Length, token);
            await stream.FlushAsync(token);
        }
    }
}
