using Vortice.Direct3D11;
using Vortice.DXGI;

sealed class VideoScale : IDisposable
{
    readonly ID3D11VideoDevice videoDevice;
    readonly ID3D11VideoContext videoContext;
    readonly ID3D11VideoProcessorEnumerator enumerator;
    readonly ID3D11VideoProcessor processor;
    readonly ID3D11VideoProcessorInputView inputView;
    readonly ID3D11VideoProcessorOutputView outputView;
    readonly ID3D11Texture2D input;
    readonly ID3D11Texture2D output;
    readonly VideoProcessorStream[] streams;
    uint sequence;

    public VideoScale(ID3D11Device device, ID3D11DeviceContext context, Size source, Size target)
    {
        videoDevice = device.QueryInterface<ID3D11VideoDevice>();
        videoContext = context.QueryInterface<ID3D11VideoContext>();
        var content = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1), OutputFrameRate = new Rational(60, 1),
            InputWidth = (uint)source.Width, InputHeight = (uint)source.Height,
            OutputWidth = (uint)target.Width, OutputHeight = (uint)target.Height,
            Usage = VideoUsage.OptimalSpeed
        };
        videoDevice.CreateVideoProcessorEnumerator(content, out enumerator).CheckError();
        videoDevice.CreateVideoProcessor(enumerator, 0, out processor).CheckError();
        input = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
            (uint)source.Width, (uint)source.Height, 1, 1, BindFlags.None));
        output = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
            (uint)target.Width, (uint)target.Height, 1, 1, BindFlags.RenderTarget));
        videoDevice.CreateVideoProcessorInputView(input, enumerator, new VideoProcessorInputViewDescription
            { ViewDimension = VideoProcessorInputViewDimension.Texture2D }, out inputView).CheckError();
        videoDevice.CreateVideoProcessorOutputView(output, enumerator, new VideoProcessorOutputViewDescription
            { ViewDimension = VideoProcessorOutputViewDimension.Texture2D }, out outputView).CheckError();
        videoContext.VideoProcessorSetStreamAutoProcessingMode(processor, 0, false);
        videoContext.VideoProcessorSetStreamSourceRect(processor, 0, true, new Vortice.RawRect(0, 0, source.Width, source.Height));
        videoContext.VideoProcessorSetStreamDestRect(processor, 0, true, new Vortice.RawRect(0, 0, target.Width, target.Height));
        streams = [new VideoProcessorStream { Enable = true, InputSurface = inputView }];
    }

    public ID3D11Texture2D Resize(ID3D11DeviceContext context, ID3D11Texture2D texture)
    {
        context.CopyResource(input, texture);
        videoContext.VideoProcessorBlt(processor, outputView, sequence++, 1, streams).CheckError();
        return output;
    }

    public void Dispose()
    {
        outputView.Dispose();
        inputView.Dispose();
        output.Dispose();
        input.Dispose();
        processor.Dispose();
        enumerator.Dispose();
        videoContext.Dispose();
        videoDevice.Dispose();
    }
}
