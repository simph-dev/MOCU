using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

using Simph.Core.Geometry;
using Simph.Core.Motion.Compensation;
using Simph.Core.Motion.Limits;
using Simph.Moog;

using Xunit;

namespace Simph.Core.Tests;

/// <summary>
/// config/rig-setup.json and the calibration files it names: the files the
/// probe (and later the daemon) reads the platform from. These read the real
/// files, unlike the other tests, which use LabSetup's written-out copy.
/// </summary>
public class RigSetupTests
{
    private static string SetupPath => RigSetup.DefaultPath;
    private static string CalibrationFolder => Path.Combine(Path.GetDirectoryName(SetupPath)!, "calibrations");

    private static RigSetup TheLabsSetup() => RigSetup.Load(SetupPath);

    /// <summary>
    /// The lab's setup and calibrations, copied to a folder of their own with
    /// the given edits, and read from there.
    /// </summary>
    private static RigSetup LoadEdited(Func<string, string>? setup = null, string? calibration = null, Func<string, string>? edit = null)
    {
        string folder = Path.Combine(Path.GetTempPath(), "simph-rig-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "calibrations"));

        try
        {
            string setupText = File.ReadAllText(SetupPath);
            File.WriteAllText(Path.Combine(folder, "rig-setup.json"), setup == null ? setupText : setup(setupText));

            foreach (string file in Directory.GetFiles(CalibrationFolder, "*.json"))
            {
                string text = File.ReadAllText(file);
                if (Path.GetFileNameWithoutExtension(file) == calibration && edit != null)
                    text = edit(text);

                File.WriteAllText(Path.Combine(folder, "calibrations", Path.GetFileName(file)), text);
            }

            return RigSetup.Load(Path.Combine(folder, "rig-setup.json"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string CalibrationId(string kind) =>
        TheLabsSetup().Calibrations.Single(c => c.Kind == kind).Id;

    private static double Parameter(string kind, string name)
    {
        string path = TheLabsSetup().Calibrations.Single(c => c.Kind == kind).Path;
        using var calibration = JsonDocument.Parse(File.ReadAllText(path));
        return calibration.RootElement.GetProperty("parameters").GetProperty(name).GetDouble();
    }


    // ---------------------------------------------------------------- the lab's files

    [Fact]
    public void The_lab_s_setup_reads_with_a_drive_and_a_legs_calibration()
    {
        var setup = TheLabsSetup();

        Assert.Equal(new[] { "drive", "legs" }, setup.Calibrations.Select(c => c.Kind));
        Assert.All(setup.Calibrations, c => Assert.True(File.Exists(c.Path), c.Path));
        Assert.Equal(Pose6.Translation(0, 0, -0.22), setup.Neutral);
        Assert.Equal("192.168.2.1:16384", setup.Mbc.ToString());
        Assert.Equal(5.0, setup.StopLogsBelowFreeGigabytes);
    }

    [Fact]
    public void Without_a_logs_section_the_logs_stop_at_5_GB_free()
    {
        var setup = LoadEdited(text => text.Replace("\"logs\": { \"stopBelowFreeGigabytes\": 5 }", "\"other\": 1"));
        Assert.Equal(RigSetup.DefaultStopLogsBelowFreeGigabytes, setup.StopLogsBelowFreeGigabytes);

        var edited = LoadEdited(text => text.Replace("\"stopBelowFreeGigabytes\": 5", "\"stopBelowFreeGigabytes\": 12.5"));
        Assert.Equal(12.5, edited.StopLogsBelowFreeGigabytes);
    }

    [Fact]
    public void The_drive_model_is_the_drive_calibration_s()
    {
        var model = TheLabsSetup().Model;

        Assert.Equal(TimeSpan.FromMilliseconds(Parameter("drive", "driveLagMilliseconds")), model.DriveLag);
        Assert.Equal(Parameter("drive", "driveDirectShare"), model.DriveDirectShare);
    }

    /// <summary>
    /// Stroke is counted from the retracted leg length the legs calibration
    /// measured; the limits on stroke are the MBC's, from the setup.
    /// </summary>
    [Fact]
    public void The_leg_limits_count_stroke_from_the_calibrated_retracted_length()
    {
        var legs = TheLabsSetup().Envelope.Legs;
        double retracted = Parameter("legs", "retractedJointLengthMetres");

        Assert.NotNull(legs);
        Assert.Equal(retracted + 0.02032, legs!.ShortestMetres, 9);
        Assert.Equal(retracted + 0.32004, legs.LongestMetres, 9);
    }

    /// <summary>
    /// Heave was left unchecked until 2026-11-25. The bound is the data sheet's
    /// excursion about neutral; a movement that goes past it is refused.
    /// </summary>
    [Fact]
    public void Heave_is_bounded_about_neutral()
    {
        var heave = TheLabsSetup().Envelope[Axis.Heave];

        Assert.True(heave.PositionKnown);
        Assert.Equal(-0.22 - 0.178, heave.MinPosition, 9);
        Assert.Equal(-0.22 + 0.178, heave.MaxPosition, 9);
    }

    /// <summary>
    /// The lab's stimulus, compensated with the machine as the files describe
    /// it, passes the lab's limits at every heading the experiments use.
    /// </summary>
    [Theory]
    [InlineData(-16.0)]
    [InlineData(0.0)]
    [InlineData(16.0)]
    public void The_lab_s_stimulus_passes_the_lab_s_limits(double headingDegrees)
    {
        var setup = TheLabsSetup();
        var table = new CompensatedMotion(LabSetup.Intended(headingDegrees), setup.Model).Table();

        var result = new MotionValidator(setup.Envelope).Validate(table);

        Assert.True(result.Accepted, string.Join("; ", result.Issues));
    }

    /// <summary>
    /// A calibration is never edited once committed: a new one is a new file.
    /// Each committed file is listed here with its fingerprint (carriage
    /// returns removed, see CalibrationFile.Fingerprint). Adding a calibration
    /// means adding its line; a failure here means a committed calibration was
    /// changed, and the change should become a new file instead.
    /// </summary>
    [Fact]
    public void Calibration_files_are_never_edited()
    {
        var committed = new Dictionary<string, string>
        {
            ["2026-11-25-drive.json"] = "1db8ab17dd1a599b8e6df63243b82a740d9ed66a3cc4b00e6f6e65c4137f5630",
            ["2026-11-25-legs.json"] = "7ee36d031c3f433c941d435204c2818f5441cd787ba5a8022db5e30d69ca4e9c",
        };

        foreach (string file in Directory.GetFiles(CalibrationFolder, "*.json"))
        {
            string name = Path.GetFileName(file);

            Assert.True(committed.ContainsKey(name), $"{name} is not in the list of committed calibrations; add its fingerprint.");
            Assert.True(committed[name] == CalibrationFile.Fingerprint(File.ReadAllText(file)),
                $"{name} has changed since it was committed. Calibrations are never edited: make the change a new calibration file.");
        }
    }


    // ---------------------------------------------------------------- mistakes

    [Fact]
    public void A_bound_left_null_stays_unchecked()
    {
        var setup = LoadEdited(setup: s => s.Replace("\"min\": -0.398, \"max\": -0.042", "\"min\": null, \"max\": null"));

        Assert.False(setup.Envelope[Axis.Heave].PositionKnown);
    }

    [Fact]
    public void A_missing_field_is_named()
    {
        var error = Assert.Throws<FormatException>(() => LoadEdited(setup: s => s.Replace("\"minStroke\"", "\"minimumStroke\"")));

        Assert.Contains("minStroke", error.Message);
    }

    [Fact]
    public void A_missing_field_in_a_calibration_is_named_with_the_calibration()
    {
        string drive = CalibrationId("drive");

        var error = Assert.Throws<FormatException>(() =>
            LoadEdited(calibration: drive, edit: c => c.Replace("\"driveDirectShare\":", "\"directShare\":")));

        Assert.Contains("driveDirectShare", error.Message);
        Assert.Contains(drive, error.Message);
    }

    /// <summary>
    /// A technician changes ACC_LIM on the MBC and the setup with it: the drive
    /// calibration, fitted through the old filter, no longer describes the
    /// machine and is refused instead of compensating wrongly.
    /// </summary>
    [Fact]
    public void A_calibration_measured_with_another_filter_acceleration_is_refused()
    {
        var error = Assert.Throws<FormatException>(() =>
            LoadEdited(setup: s => s.Replace("\"filterAcceleration\": { \"surge\": 2.0,", "\"filterAcceleration\": { \"surge\": 2.5,")));

        Assert.Contains("filterAcceleration.surge", error.Message);
        Assert.Contains(CalibrationId("drive"), error.Message);
    }

    [Fact]
    public void A_calibration_measured_with_another_geometry_is_refused()
    {
        var error = Assert.Throws<FormatException>(() =>
            LoadEdited(setup: s => s.Replace("\"baseRadial\": 0.7874", "\"baseRadial\": 0.7875")));

        Assert.Contains("geometry.baseRadial", error.Message);
    }

    [Fact]
    public void A_calibration_whose_id_is_not_its_file_name_is_refused()
    {
        string drive = CalibrationId("drive");

        var error = Assert.Throws<FormatException>(() =>
            LoadEdited(calibration: drive, edit: c => c.Replace($"\"id\": \"{drive}\"", "\"id\": \"2099-01-01-drive\"")));

        Assert.Contains("\"id\"", error.Message);
    }

    /// <summary>The setup may carry comments; a calibration may not, so that Python's json module reads it.</summary>
    [Fact]
    public void A_calibration_with_comments_is_refused()
    {
        var error = Assert.Throws<FormatException>(() =>
            LoadEdited(calibration: CalibrationId("drive"), edit: c => "// measured on a good day\n" + c));

        Assert.Contains("calibrations/", error.Message);
    }

    [Fact]
    public void Leg_limits_without_a_legs_calibration_are_refused()
    {
        var error = Assert.Throws<FormatException>(() =>
            LoadEdited(setup: s => Regex.Replace(s, ",\\s*\"legs\":\\s*\"[^\"]*\"", "")));

        Assert.Contains("safetyLimits.legs", error.Message);
    }


    [Fact]
    public void The_longest_movement_is_15_s()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), TheLabsSetup().Envelope.MaxDuration);
    }

    [Fact]
    public void A_setup_without_the_longest_movement_is_refused()
    {
        var error = Assert.Throws<FormatException>(() => LoadEdited(setup: s => s.Replace("\"maxMovementSeconds\": 15,", "")));
        Assert.Contains("maxMovementSeconds", error.Message);
    }

    /// <summary>Fable's S12: a sign slipped into a limit is refused, naming the axis.</summary>
    [Fact]
    public void A_negative_speed_limit_is_refused_with_its_axis()
    {
        var error = Assert.Throws<FormatException>(() =>
            LoadEdited(setup: s => s.Replace("\"speed\": 0.3, \"acceleration\": 2.0", "\"speed\": -0.3, \"acceleration\": 2.0")));

        Assert.Contains("safetyLimits.heave", error.Message);
        Assert.Contains("speed", error.Message);
    }
}
