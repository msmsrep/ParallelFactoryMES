---
layout: default
title: Reports, labels and scanning
nav_url: reports.html
lead: The reports you can print, and how to work with barcodes and QR codes.
prev_url: maintenance.html
prev_title: Equipment maintenance and tools
next_url: roles.html
next_title: Roles and permissions
---

## Reports you can print

Pressing a report button opens a print page **in a new tab**.
Print or save as PDF with the print button at the top of the page or with the browser's print function (Ctrl+P).

| Report | Where to print it from | Contents |
|---|---|---|
| Work instruction | **Instruction** in the Work Orders list or the manufacturing order details | Work order number, order number, product, process, planned quantity, assignee, equipment, and the components used in this process (the order's planned materials) |
| Lot tag (label) | **Lot tag** on Receiving, Inventory or Traceability | Product, quantity, production / receiving date, expiry date, status, grade, and a **barcode (or QR code) of the lot number** |
| Inspection certificate | **Inspection certificate** in the inspection details | Specification limits, measured values and judgment for each inspection item |
| Shipping slip | **Shipping slip** in Shipping | Destination, planned date and lines |
| Shipment judgment | **Judgment doc** in Shipment Judgments | Judgment result, judged by and judgment date |
| Count sheet | **Count sheet** in Stocktaking | The lines to be counted (for writing in the counts) |
| Labels for shelves, equipment and tools | **Print labels** on the Location, Equipment or Tools tab of Master Data | A barcode (or QR code) of the location code, asset number or tool code. [How to use](#master-labels) |
| Instructions by product | **View or print the instructions for a product** in the Setup Guide | The steps for each role, with the names of the processes, materials, inspection items and put-away location of the selected product. [How to use](getting-started.html#usage) |

<div class="note">
<p>To keep a PDF, choose "Save as PDF" (Microsoft Print to PDF and so on) as the printer in the print dialog.</p>
</div>

---

## Working with barcodes and QR codes

### Barcodes and QR codes on reports

A code for scanning is printed on the reports: the lot number on lot tags, the work order number on work instructions, the shipping number on shipping slips, and the target lot number on inspection certificates and shipment judgments.
Choose one code type for the factory (`Printing__CodeType` in [Settings](operations.html#settings)).

| Value | Printed code | Suitable for |
|---|---|---|
| `Code128` (default) | Barcode (Code128) | Readable by both USB barcode readers and cameras. Dates and serial numbers are encoded compactly |
| `QrCode` | QR code | Sites that scan with readers or cameras that support 2D codes. Fits in about 1.5 cm square |
| `Both` | Both a barcode and a QR code | Sites that use both 1D-only readers and 2D readers |
| `Code39` | Barcode (Code39) | Sites with old readers that cannot read Code128 (the default in earlier versions; lowercase letters are printed in uppercase) |

Every code contains only the number, so scanning works the same way whichever type you choose.

<div class="note">
<p><strong>1D-only barcode readers (laser or CCD) cannot read QR codes.</strong> Before you choose <code>QrCode</code>, check that the readers on site support 2D codes.</p>
</div>

If you print lot tags when receiving and when production is completed and attach them to the goods, later work can be done by scanning.

### Labels for shelves, equipment and tools  {#master-labels}

**Left menu: Master Data → Location / Equipment / Tools → Print labels**

Prints the labels you select, either arranged on A4 paper or one by one on label paper. Deactivated entries are not listed.

1. Choose the **Print layout**. For **One label per page (label paper)**, see [below](#label-one-by-one).
2. Choose the **Code type**. It starts with the type set for the factory (`Printing__CodeType`). Changing it here does not change the factory setting.
3. Choose the **Text position** (Above, Below, Left or Right) and the **Text to print**.
   You can print the code text, shelf number and work center for locations; the code text, name and work center for equipment; and the code text and name for tools. If you clear all of them, only the code is printed.
4. Select the labels to print. You can filter the list and then select them together with **Select all shown**.
5. Check the sizes and press **Print labels / PDF**.

For each label, the **Code size** (including the blank margin needed for scanning) and the **Label size** including the text are shown in centimeters, width × height.
Check before printing that the label fits where you will attach it. The thin dashed lines on A4 sheets are for cutting the labels apart.

<div class="warn">
<p><strong>Print at 100% scale.</strong> If you scale the page with "Fit to paper" and so on, the labels will not match the sizes shown and may not be readable.</p>
</div>

#### Printing one label per page on label paper  {#label-one-by-one}

Use this for rolls in a label printer and so on. If you choose **One label per page (label paper)** for **Print layout**,
the selected labels are printed one per page, in the same order as the list, in a single print operation.

1. Enter the dimensions of the label paper in **Paper width (cm)** and **Paper height (cm)**. They start with the size that fits the largest selected label. If you clear a field, it returns to that size.
2. In the print dialog, choose the label printer and **set the paper size on the printer to the same dimensions**. If they differ, labels may be shrunk or split over two pages.

Labels that do not fit on the paper size entered are not shrunk; they are left out of printing.
The page dimensions have been checked with Microsoft Edge. If another browser does not apply the paper size, use Edge.

For the following labels, the reason is shown under **Note** in the list.

| Note | What to do |
|---|---|
| The code has characters that cannot be represented (not printed) | Barcodes cannot represent Japanese characters and so on. Code39 also cannot represent characters such as `_` and `#`. Choose QR code |
| The label does not fit on the paper (not printed) | The label is too large for the paper. Choose QR code or print less text. For label paper, also check the dimensions entered |
| Another code differs only in uppercase and lowercase | Scanning does not distinguish uppercase from lowercase, so a single entry cannot be identified. Change one of the codes |

### Where scanning can be used

| Screen | Used for |
|---|---|
| Receiving | Registering the supplier's lot number as is |
| Inventory | Searching inventory by lot number |
| Picking & Issuing | Checking the actual label against the allocated lot when picking |
| Inspections | Specifying the lot to inspect |
| Traceability | Specifying the lot to trace |
| Screens with a search-and-select field for products, lots, work orders or shipping orders | Selecting by scanning the number (material consumption, shipping, transfer orders, work time and so on) |
| Screens with a field for selecting a location, equipment or a tool | Selecting by scanning the code on the label attached to the shelf, equipment or tool ([printing labels](#master-labels)) |
| Master Data and Maintenance | Registering codes, asset numbers, serial numbers, shelf numbers and procedure numbers by scanning |

### How to read codes

| Method | Preparation | How to use it |
|---|---|---|
| USB barcode reader | Just connect it to the device by USB (it is recognized as a keyboard) | Click the field and then scan. The Enter sent by the reader confirms the input. For fields that select a location, equipment or a tool, click the **Scan** field next to it |
| The device's camera | An HTTPS connection is required | Press **📷 Camera** and show the code. Once read, it is entered automatically and the camera stops |
| Typing | None | Type directly with the keyboard |

<div class="warn">
<p><strong>Camera scanning works only over HTTPS or on <code>localhost</code>.</strong>
This is a browser security restriction and cannot be worked around by the system.</p>
<p>If you run on a LAN over HTTP, <strong>we recommend using a USB barcode reader</strong>.
To use the camera, put the system behind a reverse proxy (IIS / nginx) with HTTPS
(<a href="security.html#https">Running with HTTPS</a>).</p>
</div>

It works on PCs, smartphones and tablets that have a camera. On devices without one, the **📷 Camera** button is not shown.
If the camera cannot be started, the reason is shown under the button (see [Troubleshooting](troubleshooting.html)).

If the browser asks for permission to use the camera, choose "Allow".
If you denied it once, you can change the permission from the icon in the browser's address bar.

---

## Tips for the shop floor

- **Print and attach a lot tag as soon as goods are received.** All later picking checks, inspections and tracing can then be done by scanning.
- **Always check before carrying out picking.** The Match / Mismatch display is for visual checking, and the execute button can be pressed even on a mismatch.
- **Hand out work instructions to each process.** They list the components used in that process (including alternate parts), which helps prevent mixing up components.
