using HalconDotNet;
using Measure.Halcon.Demo.Helper;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Measure.Halcon.Demo.Engine
{
    internal class CameraImageSource : IImageSource
    {
        private readonly HikCamera _hikCamera;
        public string Name { get { return "相机"; } }

        public int IntervalMs { get { return 0; } }

        public bool StopOnError { get { return true; } }

        public OperationResult GrabImage(out HObject image, CancellationToken token)
        {
          return  _hikCamera.GrabImage(out image,token);
        }

        public CameraImageSource(HikCamera hikCamera)
        {
            _hikCamera = hikCamera;
        }

        public OperationResult GrabOneShot(out HObject image)
        {
            return _hikCamera.GrabOneShot(out image);
        }
    }
}
