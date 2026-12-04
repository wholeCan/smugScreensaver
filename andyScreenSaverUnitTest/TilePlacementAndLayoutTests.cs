using andyScreenSaver;
using andyScreenSaver.windows.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;

namespace andyScreenSaverUnitTest
{
    [TestClass]
    public class TilePlacementAndLayoutTests
    {
        [TestMethod]
        public void TilePlacementService_VisitsEveryCellOnceBeforeRepeating()
        {
            const int width = 4;
            const int height = 3;
            const int totalCells = width * height;

            var lm = new listManager(totalCells);
            var placement = new TilePlacementService(lm, () => width, () => height);

            var visited = new HashSet<Tuple<int, int>>();
            for (int i = 0; i < totalCells; i++)
            {
                var cell = placement.PickNextCell();
                Assert.IsTrue(cell.Item1 >= 0 && cell.Item1 < width, $"X out of bounds: {cell.Item1}");
                Assert.IsTrue(cell.Item2 >= 0 && cell.Item2 < height, $"Y out of bounds: {cell.Item2}");
                Assert.IsTrue(visited.Add(cell), $"Cell {cell} repeated before all {totalCells} cells were visited.");
                placement.MarkPlaced(cell.Item1, cell.Item2);
            }

            Assert.AreEqual(totalCells, visited.Count);
        }

        [TestMethod]
        public void TilePlacementService_ResetsAndStartsNewCycleAfterFillingGrid()
        {
            const int width = 2;
            const int height = 2;
            const int totalCells = width * height;

            var lm = new listManager(totalCells);
            var placement = new TilePlacementService(lm, () => width, () => height);

            // Fill first cycle
            for (int i = 0; i < totalCells; i++)
            {
                var cell = placement.PickNextCell();
                placement.MarkPlaced(cell.Item1, cell.Item2);
            }

            // Second cycle should again visit all cells cleanly without stuck duplicates
            var secondCycle = new HashSet<Tuple<int, int>>();
            for (int i = 0; i < totalCells; i++)
            {
                var cell = placement.PickNextCell();
                Assert.IsTrue(secondCycle.Add(cell), $"Second cycle repeated cell {cell} prematurely.");
                placement.MarkPlaced(cell.Item1, cell.Item2);
            }

            Assert.AreEqual(totalCells, secondCycle.Count);
        }

        [TestMethod]
        public void ListManager_TracksDuplicatesAndClearsAtMaxItems()
        {
            var lm = new listManager(2);
            var a = new Tuple<int, int>(0, 0);
            var b = new Tuple<int, int>(1, 0);

            Assert.IsFalse(lm.isInList(a));
            lm.addToList(a);
            Assert.IsTrue(lm.isInList(a));

            // Adding duplicate doesn't trigger clear
            lm.addToList(a);
            Assert.IsTrue(lm.isInList(a));

            // Adding second distinct item hits maxItems == 2 and resets the cycle
            lm.addToList(b);
            Assert.IsFalse(lm.isInList(a));
            Assert.IsFalse(lm.isInList(b));
        }

        [TestMethod]
        public void LayoutHelper_CalculatesPositiveCellDimensionsAndRowMajorIndex()
        {
            var helper = new LayoutHelper(
                getWidth: () => 1920,
                getHeight: () => 1080,
                getGridWidth: () => 4,
                getGridHeight: () => 3,
                getBorderWidth: () => 4);

            Assert.IsTrue(helper.CalculateImageWidth() > 0);
            Assert.IsTrue(helper.CalculateImageHeight() > 0);
            Assert.AreEqual(480 - (100.0 / 16.0), helper.CalculateImageWidth(), 0.001);
            Assert.AreEqual(360 - (100.0 / 8.0), helper.CalculateImageHeight(), 0.001);

            Assert.AreEqual(0, helper.GetImageIndex(0, 0));
            Assert.AreEqual(3, helper.GetImageIndex(3, 0));
            Assert.AreEqual(4, helper.GetImageIndex(0, 1));
            Assert.AreEqual(11, helper.GetImageIndex(3, 2));
        }
    }
}
