using HalconDotNet;
using MvCameraControl;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Measure.Halcon.Demo.Helper
{
    internal class HikCamera : IDisposable
    {
        private static Object _sdkLock = new Object();

        private LogHelper _log;

        private const DeviceTLayerType deviceTLayerType = DeviceTLayerType.MvGigEDevice | DeviceTLayerType.MvUsbDevice |
        DeviceTLayerType.MvGenTLCameraLinkDevice | DeviceTLayerType.MvGenTLCXPDevice |
        DeviceTLayerType.MvGenTLXoFDevice | DeviceTLayerType.MvGenTLXoCDevice |
        DeviceTLayerType.MvVirGigEDevice | DeviceTLayerType.MvVirUsbDevice;
        private static int _refCount = 0;

        private BlockingCollection<HObject> _frameQueue = new BlockingCollection<HObject>(5);
        IDevice _device;

        public bool IsVirtualCamera
        {
            get
            {
                if (_device == null || _device.DeviceInfo == null) return false;
                var t = _device.DeviceInfo.TLayerType;
                return t == DeviceTLayerType.MvVirGigEDevice || t == DeviceTLayerType.MvVirUsbDevice;
            }
        }
        private volatile bool _isGrabbing;

        public HikCamera(LogHelper log)
        {
            _log = log;
            InitializeSDK();
        }

        public void Dispose()
        {
            CloseCam();
            lock (_sdkLock)
            {
                if (_refCount > 0 && --_refCount == 0) SDKSystem.Finalize();
            }

        }

        private void InitializeSDK()
        {
            lock (_sdkLock)
            {

                if (_refCount == 0)
                {
                    int ret = SDKSystem.Initialize();
                    if (ret != MvError.MV_OK)
                    {
                        _log.Warn(string.Format("MVS SDK 初始化失败：0x{0:X8}", ret));
                    }
                    else
                    {
                        _refCount++;
                    }
                }
            }
        }

        public OperationResult OpenCam(int CameraIndex)
        {
            try
            {
                CloseCam();
                List<IDeviceInfo> deviceInfoList;

                int ret = DeviceEnumerator.EnumDevices(deviceTLayerType, out deviceInfoList);
                if (ret != MvError.MV_OK)
                {
                    return OperationResult.CreateFailResult(string.Format("枚举相机失败：0x{0:X8}", ret));
                }

                if (deviceInfoList == null || deviceInfoList.Count == 0)
                {
                    return OperationResult.CreateFailResult("未发现可用相机");
                }

                if (CameraIndex < 0 || CameraIndex >= deviceInfoList.Count)
                {
                    return OperationResult.CreateFailResult("相机选择错误");
                }

                IDeviceInfo deviceInfo = deviceInfoList[CameraIndex];

                _device = DeviceFactory.CreateDevice(deviceInfo);

                ret = _device.Open();

                if (ret != MvError.MV_OK)
                {
                    CloseCam();
                    return OperationResult.CreateFailResult(string.Format("打开相机失败--：0x{0:X8}", ret));
                }

                // 仅真 GigE 相机探测最佳包长；虚拟相机失败不阻断流程
                if (_device is IGigEDevice gigeDev && !IsVirtualCamera)
                {
                    int packetSize;
                    if (gigeDev.GetOptimalPacketSize(out packetSize) == MvError.MV_OK && packetSize > 0)
                    {
                        _device.Parameters.SetIntValue("GevSCPSPacketSize", packetSize);
                    }
                }

                // 默认先设为连续模式（TriggerMode = Off），切触发时再打开
                _device.Parameters.SetEnumValueByString("TriggerMode", "Off");
                if (IsVirtualCamera)
                {
                    _device.Parameters.SetIntValue("Width", 1392);
                    _device.Parameters.SetIntValue("Height", 1032);
                    _device.Parameters.SetEnumValueByString("PixelFormat", "Mono8");
                }


                // 设内部缓存节点数为 5（默认仅 1，处理稍慢就丢帧）
                _device.StreamGrabber.SetImageNodeNum(5);
                _device.StreamGrabber.FrameGrabedEventEx += OnFrameGrabbed;
                ret = _device.StreamGrabber.StartGrabbing();
                if (ret != MvError.MV_OK)
                {
                    CloseCam();
                    return OperationResult.CreateFailResult(string.Format("开启取流失败：0x{0:X8}", ret));
                }

                _isGrabbing = true;
                return OperationResult.CreateSuccessResult("打开相机成功：" + deviceInfo.ModelName + " (" + deviceInfo.SerialNumber + ")");
            }
            catch (Exception ex)
            {

                return OperationResult.CreateFailResult("打开相机异常", ex);
            }



        }

        public bool IsCameraOpen()
        {
            IDevice device = _device;
            return device != null && device.IsConnected;
        }

        public double GetExposureTime()
        {
            IDevice dev = _device;
            if (dev == null || !dev.IsConnected) return 0;
            IFloatValue val;
            int ret = dev.Parameters.GetFloatValue("ExposureTime", out val);
            return ret == MvError.MV_OK ? val.CurValue : 0;
        }

        public OperationResult SetExposureTime(double exposureTime)
        {
            IDevice dev = _device;
            if (dev == null || !dev.IsConnected) return OperationResult.CreateFailResult("相机未打开");
            dev.Parameters.SetEnumValue("ExposureAuto", 0); // 关自动曝光
            int ret = dev.Parameters.SetFloatValue("ExposureTime", (float)exposureTime);
            return ret == MvError.MV_OK
                ? OperationResult.CreateSuccessResult("设置曝光成功")
                : OperationResult.CreateFailResult(string.Format("设置曝光失败：0x{0:X8}", ret));
        }

        public double GetGain()
        {
            IDevice dev = _device;
            if (dev == null || !dev.IsConnected) return 0;
            IFloatValue val;
            int ret = dev.Parameters.GetFloatValue("Gain", out val);
            return ret == MvError.MV_OK ? val.CurValue : 0;
        }

        public OperationResult SetGain(double gain)
        {
            IDevice dev = _device;
            if (dev == null || !dev.IsConnected) return OperationResult.CreateFailResult("相机未打开");
            dev.Parameters.SetEnumValue("GainAuto", 0); // 关自动增益
            int ret = dev.Parameters.SetFloatValue("Gain", (float)gain);
            return ret == MvError.MV_OK
                ? OperationResult.CreateSuccessResult("设置增益成功")
                : OperationResult.CreateFailResult(string.Format("设置增益失败：0x{0:X8}", ret));
        }

        public bool GetTriggerMode()
        {
            IDevice dev = _device;
            if (dev == null || !dev.IsConnected) return false;
            IEnumValue val;
            int ret = dev.Parameters.GetEnumValue("TriggerMode", out val);
            return ret == MvError.MV_OK
                && val.CurEnumEntry != null
                && string.Equals(val.CurEnumEntry.Symbolic, "On", StringComparison.OrdinalIgnoreCase);
        }

        public OperationResult SetTriggerMode(bool triggerOn, bool useSoftwareTrigger = true)
        {
            IDevice dev = _device;
            if (dev == null || !dev.IsConnected) return OperationResult.CreateFailResult("相机未打开");

            int ret = dev.Parameters.SetEnumValueByString("TriggerMode", triggerOn ? "On" : "Off");
            if (ret != MvError.MV_OK)
                return OperationResult.CreateFailResult(string.Format("设置 TriggerMode 失败：0x{0:X8}", ret));

            if (triggerOn)
            {
                string source = (useSoftwareTrigger || IsVirtualCamera) ? "Software" : "Line0";
                ret = dev.Parameters.SetEnumValueByString("TriggerSource", source);
                if (ret != MvError.MV_OK)
                    return OperationResult.CreateFailResult(string.Format("设置 TriggerSource({0}) 失败：0x{1:X8}", source, ret));

                if (source == "Line0")
                {
                    dev.Parameters.SetEnumValueByString("TriggerActivation", "RisingEdge");
                }
            }

            ClearFrameQueue();
            return OperationResult.CreateSuccessResult(triggerOn ? "已切换为触发模式" : "已切换为连续模式");
        }

        public OperationResult ExecuteSoftwareTrigger()
        {
            IDevice dev = _device;
            if (dev == null || !dev.IsConnected || !_isGrabbing)
                return OperationResult.CreateFailResult("软触发失败：相机未打开或未开启取流");

            int ret = dev.Parameters.SetCommandValue("TriggerSoftware");
            return ret == MvError.MV_OK
                ? OperationResult.CreateSuccessResult("软触发已下发")
                : OperationResult.CreateFailResult(string.Format("软触发失败：0x{0:X8}", ret));
        }
        public OperationResult CloseCam()
        {
            if (_device == null)
            {
                return OperationResult.CreateSuccessResult("相机已关闭");
            }
            try
            {


                if (_isGrabbing)
                {
                    _device.StreamGrabber.StopGrabbing();
                    _device.StreamGrabber.FrameGrabedEventEx -= OnFrameGrabbed;
                    _isGrabbing &= false;

                }
                ClearFrameQueue();
                if (_device.IsConnected)
                {
                    _device.Close();
                }

                return OperationResult.CreateSuccessResult("相机已关闭");
            }
            finally
            {
                _device.Dispose();
                _isGrabbing = false;
                _device = null;

            }
        }

        /// <summary>清空队列中残留的旧图并释放 HALCON 句柄，防止泄漏或拿到过期帧。</summary>
        public void ClearFrameQueue()
        {
            HObject oldImage;
            while (_frameQueue.TryTake(out oldImage))
            {
                if (oldImage != null) oldImage.Dispose();
            }
        }

        private OperationResult ConvertToHObject(IImage img, out HObject hImage)
        {
            hImage = null;
            IImage converted = null;

            try
            {
                if (img == null || img.PixelDataPtr == IntPtr.Zero)
                    return OperationResult.CreateFailResult("图像数据指针为空");

                int width = (int)img.Width;
                int height = (int)img.Height;

                // 1. 黑白 8 位：直接拷贝生成单通道 HObject
                if (img.PixelType == MvGvspPixelType.PixelType_Gvsp_Mono8)
                {
                    HOperatorSet.GenImage1(out hImage, "byte", width, height, img.PixelDataPtr);
                    return OperationResult.CreateSuccessResult("转图成功");
                }

                // 2. 交错 8 位彩图（RGB8 / BGR8）：直接拷贝生成三通道 HObject
                if (img.PixelType == MvGvspPixelType.PixelType_Gvsp_RGB8_Packed ||
                    img.PixelType == MvGvspPixelType.PixelType_Gvsp_BGR8_Packed)
                {
                    string fmt = (img.PixelType == MvGvspPixelType.PixelType_Gvsp_BGR8_Packed) ? "bgr" : "rgb";
                    HOperatorSet.GenImageInterleaved(
                        out hImage, img.PixelDataPtr, fmt,
                        width, height, -1, "byte", 0, 0, 0, 0, -1, 0);
                    return OperationResult.CreateSuccessResult("转图成功");
                }

                // 3. 其他格式（Bayer / Mono10 / Mono12 / YUV 等）：先让 SDK 转成 RGB8，再进 HALCON
                //    提示：如果你们的算法全程只需要灰度图，这里也可以直接转成 PixelType_Gvsp_Mono8 再走 GenImage1
                int ret = _device.PixelTypeConverter.ConvertPixelType(
                    img, out converted, MvGvspPixelType.PixelType_Gvsp_RGB8_Packed);

                if (ret != MvError.MV_OK || converted == null)
                    return OperationResult.CreateFailResult(
                        string.Format("像素格式转换失败({0})：0x{1:X8}", img.PixelType, ret));

                HOperatorSet.GenImageInterleaved(
                    out hImage, converted.PixelDataPtr, "rgb",
                    (int)converted.Width, (int)converted.Height, -1, "byte", 0, 0, 0, 0, -1, 0);

                return OperationResult.CreateSuccessResult("转图成功");
            }
            catch (Exception ex)
            {
                if (hImage != null)
                {
                    hImage.Dispose();
                    hImage = null;
                }
                return OperationResult.CreateFailResult("转 HObject 异常", ex);
            }
            finally
            {
                // ConvertPixelType 创建的临时 IImage 必须手动释放，否则非托管内存泄漏
                if (converted != null)
                    converted.Dispose();
            }
        }

        private void OnFrameGrabbed(object sender, FrameGrabbedEventArgs e)
        {
            try
            {
                HObject hObject;
                var res = ConvertToHObject(e.FrameOut.Image, out hObject);
                if (!res.IsSuccess)
                {
                    _log.Result(res);
                    return;
                }
                if (!_frameQueue.TryAdd(hObject))
                {
                    HObject dropped;
                    if (_frameQueue.TryTake(out dropped))
                    {
                        dropped.Dispose();
                    }

                    if (!_frameQueue.TryAdd(hObject))
                    {
                        hObject.Dispose();
                    }
                    //_log.Warn("图像队列已满，已丢弃最旧帧（FrameNum=" + e.FrameOut.FrameNum + "）");
                }
            }
            catch (Exception ex)
            {

                _log.Fail(OperationResult.CreateFailResult("采图回调处理异常", ex));
            }
            finally
            {
                e.FrameOut.Dispose();
            }
        }

        public OperationResult GrabImage(out HObject image, CancellationToken token)
        {
            IDevice dev = _device;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (dev == null || !_isGrabbing || !dev.IsConnected)
                    {
                        image = null;
                        return OperationResult.CreateFailResult("相机已断开或已停止取流");
                    }
                    if (_frameQueue.TryTake(out image, 500, token))
                    {
                        return OperationResult.CreateSuccessResult("采图成功");
                    }

                }
                image = null;
                return OperationResult.CreateFailResult("采图停止");
            }
            catch (OperationCanceledException)
            {
                image = null;
                return OperationResult.CreateFailResult("取图已取消");
            }
            catch (Exception ex)
            {
                image = null;
                return OperationResult.CreateFailResult("取图失败", ex);
            }
        }

        public OperationResult GrabOneShot(out HObject image, int timeoutMs = 1000)
        {
            image = null;
            IDevice dev = _device;
            if (!_isGrabbing || dev == null || !dev.IsConnected)
                return OperationResult.CreateFailResult("单帧采图失败：相机未打开或未开启取流");
            ClearFrameQueue();

            if (_frameQueue.TryTake(out image, timeoutMs))
            {
                if (!ImageHelper.IsObjectValid(image))
                {
                    if (image != null)
                    {
                        image.Dispose();
                        image = null;
                        return OperationResult.CreateFailResult("单帧采图失败：图像无效");
                    }
                }
                return OperationResult.CreateSuccessResult("单帧采图成功");
            }
            return OperationResult.CreateFailResult("单帧采图超时（" + timeoutMs + "ms 内未收到图像）");
        }
    }
}
