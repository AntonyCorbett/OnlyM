using System.IO;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OnlyM.Slides;

namespace IntegrationTests;

[TestClass]
public class TestSlides
{
    [TestMethod]
    public void TestImageWithBadColorProfile()
    {
        var slideFilePath = "test" + SlideFile.FileExtension;

        var fb = new SlideFileBuilder(1920, 1080);
        fb.AddSlide(GetAbsolutePath(@"TestImages\JPGwithBadColorProfile.jpg"), true, true, true, true);

        fb.Build(slideFilePath, true);
        var file = new SlideFile(slideFilePath);
        var slide = file.GetSlide(0);
        Assert.IsNotNull(slide.Image);
    }

    [TestMethod]
    public void TestSlideCreation()
    {
        var slideFilePath = "test" + SlideFile.FileExtension;

        var fb = new SlideFileBuilder(1920, 1080);
        fb.AddSlide(GetAbsolutePath(@"TestImages\001.jpg"), true, true, true, true);
        fb.AddSlide(GetAbsolutePath(@"TestImages\002.jpg"), true, true, true, true);
        fb.AddSlide(GetAbsolutePath(@"TestImages\003.jpg"), true, true, true, true);

        fb.AddSlide(GetAbsolutePath(@"TestImages\001.jpg"), false, false, false, false);
        fb.AddSlide(GetAbsolutePath(@"TestImages\002.jpg"), false, false, false, false);
        fb.AddSlide(GetAbsolutePath(@"TestImages\003.jpg"), false, false, false, false);

        fb.Loop = true;
        fb.AutoPlay = true;
        fb.DwellTimeMilliseconds = 5000;

        fb.Build(slideFilePath, true);

        var file = new SlideFile(slideFilePath);

        for (var n = 0; n < file.SlideCount; ++n)
        {
            var slide = file.GetSlide(n);

            var encoder = new PngBitmapEncoder();
            Assert.IsNotNull(slide.Image);
            encoder.Frames.Add(BitmapFrame.Create(slide.Image));

            Assert.IsNotNull(slide.ArchiveEntryName);
            using (var fileStream = new FileStream(slide.ArchiveEntryName, FileMode.Create))
            {
                encoder.Save(fileStream);
            }
        }
    }

    [TestMethod]
    [DataRow(true, true, true)]
    [DataRow(true, false, false)] // Loop kept from before auto-play was turned off: doesn't apply
    [DataRow(false, true, false)]
    [DataRow(false, false, false)]
    public void TestLoopingNeedsAutoPlay(bool loop, bool autoPlay, bool expected)
    {
        var slideFilePath = "test-loop" + SlideFile.FileExtension;

        var fb = new SlideFileBuilder(1920, 1080);
        fb.AddSlide(GetAbsolutePath(@"TestImages\001.jpg"), false, false, false, false);
        fb.Loop = loop;
        fb.AutoPlay = autoPlay;
        fb.DwellTimeMilliseconds = 5000;

        fb.Build(slideFilePath, true);
        var file = new SlideFile(slideFilePath);

        Assert.AreEqual(loop, file.Loop); // the stored value is kept, so turning auto-play back on restores it
        Assert.AreEqual(expected, file.IsLooping);
    }

    [TestMethod]
    [DataRow(true, true, false, true)]
    [DataRow(true, false, false, false)] // AutoClose kept from before auto-play was turned off: doesn't apply
    [DataRow(true, true, true, false)] // a looping slideshow never reaches the end
    [DataRow(false, true, false, false)]
    public void TestAutoCloseNeedsAutoPlay(bool autoClose, bool autoPlay, bool loop, bool expected)
    {
        var slideFilePath = "test-autoclose" + SlideFile.FileExtension;

        var fb = new SlideFileBuilder(1920, 1080);
        fb.AddSlide(GetAbsolutePath(@"TestImages\001.jpg"), false, false, false, false);
        fb.AutoClose = autoClose;
        fb.AutoPlay = autoPlay;
        fb.Loop = loop;
        fb.DwellTimeMilliseconds = 5000;

        fb.Build(slideFilePath, true);
        var file = new SlideFile(slideFilePath);

        Assert.AreEqual(autoClose, file.AutoClose); // the stored value is kept, so turning auto-play back on restores it
        Assert.AreEqual(expected, file.IsAutoClosing);
    }

    [TestMethod]
    public void TestSlideImagesUsableWithoutTheOriginalFile()
    {
        // Slide Manager falls back to the stored image when a slide's original file has gone
        var originalPath = Path.Combine(Path.GetTempPath(), "OnlyMTestSlideOriginal.jpg");
        File.Copy(GetAbsolutePath(Path.Combine("TestImages", "001.jpg")), originalPath, true);

        var slideFilePath = "test-missing-original" + SlideFile.FileExtension;
        var fb = new SlideFileBuilder(1920, 1080);
        fb.AddSlide(originalPath, false, false, false, false);
        fb.Build(slideFilePath, true);
        File.Delete(originalPath);

        var builder = new SlideFileBuilder(1920, 1080);
        builder.Load(slideFilePath);
        var slide = Assert.ContainsSingle(builder.GetSlides());

        Assert.IsFalse(File.Exists(slide.OriginalFilePath));
        Assert.IsNotNull(slide.Image);
        Assert.IsTrue(slide.Image.IsFrozen); // so thumbnails can be made from it in parallel

        var thumbnail = System.Threading.Tasks.Task.Run(() =>
            OnlyM.CoreSys.GraphicsUtils.GetRawImageResized(
                OnlyM.CoreSys.GraphicsUtils.ImageSourceToBytes(new PngBitmapEncoder(), slide.Image)!, 192, 108)).Result;
        Assert.IsNotNull(thumbnail);
    }

    private static string GetAbsolutePath(string relativePath) => Path.GetFullPath(relativePath);
}
